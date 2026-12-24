import { Component, DestroyRef, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NgTemplateOutlet } from '@angular/common';
import { RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Dialogs } from '../../core/dialogs';
import { Events } from '../../core/events';
import { AgoPipe, BytesPipe, DurationPipe, SpeedPipe } from '../../core/format';
import { DashboardRecent, DashboardStats, DownloadState, RootFolder } from '../../core/models';
import { Poster } from '../../shared/poster/poster';
import { Progress } from '../../shared/progress/progress';
import { StateBadge } from '../../shared/state-badge/state-badge';
import { Recent } from './recent/recent';
import { DashboardTranscoding } from './transcoding/transcoding';
import { Upcoming } from './upcoming/upcoming';
import {
  GRID, GridPanel, MAX_ROWS, byPosition, cellsFor, defaultLayout, hidePanel, normalizeLayout, panelTitle, place, sameLayout,
  showPanel, sizeLabel, snapX, stepWidth, stepX, toSaved, visibleLayout, widthFor,
} from './dashboard-layout';
import { SetupChecklist } from '../../shared/setup-checklist/setup-checklist';

/** One part of a segmented bar: its share of the whole and how it is drawn in the bar and the legend. */
export interface Segment { label: string; value: number; color: string; }

/** Download states summarised on the dashboard, in display order. */
const STATES: { state: DownloadState; label: string; color: string }[] = [
  { state: 'Downloading', label: 'Downloading', color: 'bg-accent-500' },
  { state: 'FetchingMetadata', label: 'Metadata', color: 'bg-violet-500' },
  { state: 'Queued', label: 'Queued', color: 'bg-slate-500' },
  { state: 'Paused', label: 'Paused', color: 'bg-amber-500' },
  { state: 'Seeding', label: 'Seeding', color: 'bg-emerald-500' },
  { state: 'Completed', label: 'Completed', color: 'bg-emerald-700' },
  { state: 'Error', label: 'Error', color: 'bg-rose-500' },
];

const ACTIVE: DownloadState[] = ['Downloading', 'FetchingMetadata', 'Queued'];

/** How many active downloads are listed; the rest are on the Downloads page. */
export const TOP_DOWNLOADS = 5;

@Component({
  selector: 'kr-dashboard',
  imports: [SetupChecklist, NgTemplateOutlet, RouterLink, BytesPipe, SpeedPipe, DurationPipe, AgoPipe, Poster, Progress, StateBadge, Recent, Upcoming, DashboardTranscoding],
  templateUrl: './dashboard.html',
  styleUrl: './dashboard.scss',
})
export class DashboardPage implements OnInit {
  private readonly api = inject(Api);
  protected readonly auth = inject(Auth);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly dialogs = inject(Dialogs);

  protected readonly stats = signal<DashboardStats | null>(null);
  protected readonly rootFolders = signal<RootFolder[]>([]);
  protected readonly error = signal<string | null>(null);
  /** Titles played last on the media servers; null while loading or when none is set up to report play status. */
  protected readonly played = signal<DashboardRecent[] | null>(null);

  // Layout: where each panel sits on the user's grid, how big it is and whether it is hidden; saved on the server.
  protected readonly panelTitle = panelTitle;
  protected readonly sizeLabel = sizeLabel;
  private readonly grid = viewChild<ElementRef<HTMLElement>>('grid');
  /** The saved layout; null until it is known, so panels don't jump around once it arrives. */
  protected readonly layout = signal<GridPanel[] | null>(null);
  /** The layout being edited; null outside edit mode. */
  protected readonly draft = signal<GridPanel[] | null>(null);
  protected readonly editing = computed(() => this.draft() !== null);
  protected readonly saving = signal(false);
  /** Panels with nothing to show right now (re-encoding while it is off); outside edit mode the others close up over them. */
  protected readonly unavailable = signal<ReadonlySet<string>>(new Set(['transcoding']));
  /** What is placed on the grid, in reading order (the order phones stack them in). */
  protected readonly panels = computed(() => {
    const draft = this.draft();
    if (draft) {
      const shown = draft.filter(p => !p.hidden);
      // While a panel is dragged or resized, keep the order the panels had when it began: moving the element under the
      // pointer in the page would drop its pointer capture and end the drag. The grid places them by cell anyway.
      const start = (this.dragging() ?? this.resizing())?.start;
      if (!start) return shown.sort(byPosition);
      const order = new Map([...start].sort(byPosition).map((p, i) => [p.id, i]));
      return shown.sort((a, b) => (order.get(a.id) ?? Infinity) - (order.get(b.id) ?? Infinity));
    }
    const layout = this.layout() ?? [];
    // Unavailable panels stay rendered (hidden), so they can say when they have something to show again.
    const unavailable = layout.filter(p => !p.hidden && this.unavailable().has(p.id));
    return [...visibleLayout(layout, this.unavailable()).sort(byPosition), ...unavailable];
  });
  protected readonly hiddenPanels = computed(() => (this.draft() ?? []).filter(p => p.hidden));
  /** The panel being moved: where it was grabbed, the layout before the move, and where the pointer is. */
  protected readonly dragging = signal<{ id: string; pointerId: number; start: GridPanel[]; grabX: number; grabY: number; dx: number; dy: number } | null>(null);
  /** The panel being resized, with its size and the pointer position when the resize began. */
  protected readonly resizing = signal<{ id: string; pointerId: number; start: GridPanel[]; startX: number; startY: number; width: number; height: number } | null>(null);

  // Library breakdowns as segmented bars.
  protected readonly movieSegments = computed<Segment[]>(() => {
    const m = this.stats()?.library.movies;
    if (!m) return [];
    return [
      { label: 'Downloaded', value: m.downloaded, color: 'bg-emerald-500' },
      { label: 'Missing', value: m.missing, color: 'bg-rose-500' },
      { label: 'Unmonitored', value: Math.max(0, m.total - m.downloaded - m.missing), color: 'bg-slate-600' },
    ];
  });
  protected readonly episodeSegments = computed<Segment[]>(() => {
    const e = this.stats()?.library.episodes;
    if (!e) return [];
    return [
      { label: 'Downloaded', value: e.downloaded, color: 'bg-emerald-500' },
      { label: 'Missing', value: e.missing, color: 'bg-rose-500' },
      { label: 'Not aired or unmonitored', value: Math.max(0, e.total - e.downloaded - e.missing), color: 'bg-slate-600' },
    ];
  });
  protected readonly requestSegments = computed<Segment[]>(() => {
    const r = this.stats()?.requests;
    if (!r) return [];
    return [
      { label: 'Pending', value: r.pending, color: 'bg-amber-500' },
      { label: 'Approved', value: r.approved, color: 'bg-emerald-500' },
      { label: 'Declined', value: r.declined, color: 'bg-rose-500' },
    ];
  });
  protected readonly roleSegments = computed<Segment[]>(() => {
    const u = this.stats()?.users;
    if (!u) return [];
    return [
      { label: 'Admins', value: u.admins, color: 'bg-accent-500' },
      { label: 'Managers', value: u.managers, color: 'bg-violet-500' },
      { label: 'Users', value: u.users, color: 'bg-slate-500' },
    ];
  });
  protected readonly maxResolutionSize = computed(() => Math.max(1, ...(this.stats()?.library.resolutions.map(r => r.size) ?? [])));
  protected readonly maxRequester = computed(() => Math.max(1, ...(this.stats()?.users.topRequesters.map(r => r.requests) ?? [])));

  // Downloads, live from SignalR.
  protected readonly downloads = this.events.downloads;
  protected readonly downloadRate = computed(() => this.downloads().reduce((s, d) => s + d.downloadRate, 0));
  protected readonly uploadRate = computed(() => this.downloads().reduce((s, d) => s + d.uploadRate, 0));
  protected readonly active = computed(() => this.downloads().filter(d => ACTIVE.includes(d.state)));
  /** Bytes still to fetch and the overall progress of the active downloads. */
  protected readonly activeTotals = computed(() => {
    const size = this.active().reduce((s, d) => s + d.size, 0);
    const done = this.active().reduce((s, d) => s + Math.min(d.downloaded, d.size), 0);
    return { size, remaining: size - done, progress: size > 0 ? (done / size) * 100 : 0 };
  });
  /** Time until everything active is done at the current rate. */
  protected readonly eta = computed(() => {
    const rate = this.downloadRate();
    return rate > 0 ? this.activeTotals().remaining / rate : null;
  });
  protected readonly stateSegments = computed<Segment[]>(() => {
    const counts = new Map<DownloadState, number>();
    for (const d of this.downloads()) counts.set(d.state, (counts.get(d.state) ?? 0) + 1);
    return STATES.map(s => ({ label: s.label, value: counts.get(s.state) ?? 0, color: s.color })).filter(s => s.value > 0);
  });
  /** The fastest active downloads first, then by progress. */
  protected readonly topDownloads = computed(() =>
    [...this.active()].sort((a, b) => b.downloadRate - a.downloadRate || b.progress - a.progress).slice(0, TOP_DOWNLOADS));
  protected readonly errors = computed(() => this.downloads().filter(d => d.state === 'Error').length);

  ngOnInit() {
    void this.load();
    void this.loadLayout();
    void this.loadPlayed();
    // Imports, grabs and request changes alter the figures; they come in bursts, so reload at most every few seconds.
    merge(this.events.historyAdded, this.events.requestsUpdated)
      .pipe(debounceTime(3000), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => this.load());
  }

  private async load() {
    try {
      const [stats, folders] = await Promise.all([this.api.dashboard(), this.api.rootFolders().catch(() => [])]);
      this.stats.set(stats);
      this.rootFolders.set(folders);
      this.error.set(null);
    } catch (err) {
      this.error.set(errorMessage(err));
    }
  }

  private async loadLayout() {
    try {
      const saved = await this.api.dashboardLayout();
      this.layout.set(normalizeLayout(saved.panels, saved.columns));
    } catch {
      this.layout.set(defaultLayout()); // The page still works with the default.
    }
  }

  protected customize() {
    this.draft.set((this.layout() ?? defaultLayout()).map(p => ({ ...p })));
  }

  protected cancelEdit() {
    this.dragging.set(null);
    this.resizing.set(null);
    this.draft.set(null);
  }

  protected async saveLayout() {
    const panels = this.draft();
    if (!panels || this.saving()) return;
    this.saving.set(true);
    try {
      await this.api.saveDashboardLayout(toSaved(panels), GRID);
      this.layout.set(panels);
      this.draft.set(null);
      this.error.set(null);
    } catch (err) {
      this.error.set(errorMessage(err));
    } finally {
      this.saving.set(false);
    }
  }

  protected async resetLayout() {
    if (!(await this.dialogs.confirm('Put every panel back in its default place and size?', { okLabel: 'Reset' }))) return;
    this.saving.set(true);
    try {
      await this.api.resetDashboardLayout();
      this.layout.set(defaultLayout());
      this.draft.set(null);
      this.error.set(null);
    } catch (err) {
      this.error.set(errorMessage(err));
    } finally {
      this.saving.set(false);
    }
  }

  protected setAvailable(id: string, available: boolean) {
    this.unavailable.update(set => {
      if (set.has(id) !== available) return set;
      const next = new Set(set);
      if (available) next.delete(id);
      else next.add(id);
      return next;
    });
  }

  protected hide(id: string) {
    this.draft.update(panels => (panels ? hidePanel(panels, id) : null));
  }

  protected show(id: string) {
    this.draft.update(panels => (panels ? showPanel(panels, id) : null));
  }

  protected cellOf(id: string): GridPanel | undefined {
    return this.draft()?.find(p => p.id === id);
  }

  /** CSS variables that place a panel on the wide-screen grid (one based, as CSS grid lines are). */
  protected gridArea(p: GridPanel): Record<string, string> {
    return { 'grid-column': `${p.x + 1} / span ${p.w}`, 'grid-row': `${p.y + 1} / span ${p.h}` };
  }

  protected panelStyle(p: GridPanel): Record<string, string> {
    const style: Record<string, string> = { '--gc': `${p.x + 1} / span ${p.w}`, '--gr': `${p.y + 1} / span ${p.h}` };
    const d = this.dragging();
    if (d?.id === p.id) style['transform'] = `translate(${d.dx}px, ${d.dy}px)`;
    return style;
  }

  /** Unit column width, row height and gaps of the wide-screen grid, read afresh as the window may have changed. */
  private metrics() {
    const grid = this.grid()?.nativeElement;
    if (!grid) return null;
    const style = getComputedStyle(grid);
    const rect = grid.getBoundingClientRect();
    const gapX = Number.parseFloat(style.columnGap) || 0;
    const gapY = Number.parseFloat(style.rowGap) || 0;
    const rowH = Number.parseFloat(style.gridAutoRows) || 160;
    const colW = (rect.width - gapX * (GRID - 1)) / GRID;
    return { rect, gapX, gapY, colW, rowH };
  }

  /** Starts moving a panel by its handle; the panel follows the pointer and the others make room where it would land. */
  protected startDrag(event: PointerEvent, id: string, panel: HTMLElement) {
    const start = this.draft();
    if (!start || event.button !== 0) return;
    event.preventDefault();
    const handle = event.currentTarget as HTMLElement;
    handle.focus();
    handle.setPointerCapture?.(event.pointerId);
    const rect = panel.getBoundingClientRect();
    this.dragging.set({ id, pointerId: event.pointerId, start, grabX: event.clientX - rect.left, grabY: event.clientY - rect.top, dx: 0, dy: 0 });
  }

  protected dragMove(event: PointerEvent) {
    const d = this.dragging();
    const m = this.metrics();
    if (!d || d.pointerId !== event.pointerId || !m) return;
    // Where the panel's top-left corner would be, as a cell of the grid.
    const left = event.clientX - d.grabX - m.rect.left;
    const top = event.clientY - d.grabY - m.rect.top;
    const x = snapX(Math.round(left / (m.colW + m.gapX)), this.cellOf(d.id)?.w ?? 2);
    const y = Math.max(0, Math.round(top / (m.rowH + m.gapY)));
    const current = this.cellOf(d.id);
    let draft = this.draft();
    if (current && (current.x !== x || current.y !== y)) {
      draft = place(d.start, d.id, { x, y });
      if (!sameLayout(draft, this.draft() ?? [])) this.draft.set(draft);
    }
    // The panel is drawn in its new cell; offset it so it stays under the pointer.
    const cell = draft?.find(p => p.id === d.id);
    if (!cell) return;
    const cellLeft = cell.x * (m.colW + m.gapX);
    const cellTop = cell.y * (m.rowH + m.gapY);
    this.dragging.set({ ...d, dx: left - cellLeft, dy: top - cellTop });
    this.autoScroll(event.clientY);
  }

  protected endDrag(event: PointerEvent) {
    if (this.dragging()?.pointerId === event.pointerId) this.dragging.set(null);
  }

  /** Scrolls the page while a panel is dragged near the top or bottom of the window. */
  private autoScroll(clientY: number) {
    const edge = 60;
    if (clientY < edge) window.scrollBy?.({ top: -20 });
    else if (clientY > window.innerHeight - edge) window.scrollBy?.({ top: 20 });
  }

  /** Arrow keys on the move handle move the panel to the next start (a third or the half) or one row. */
  protected moveKey(event: KeyboardEvent, id: string) {
    const step = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
    const p = this.cellOf(id);
    const draft = this.draft();
    if (!step || !p || !draft) return;
    event.preventDefault();
    const x = step[0] ? stepX(p.x, p.w, step[0] as 1 | -1) : p.x;
    this.draft.set(place(draft, id, { x, y: Math.max(0, p.y + step[1]) }));
  }

  /** Starts resizing a panel from its corner; the size snaps to the allowed widths and to whole rows. */
  protected startResize(event: PointerEvent, id: string, panel: HTMLElement) {
    const start = this.draft();
    if (!start || event.button !== 0) return;
    event.preventDefault();
    event.stopPropagation();
    const handle = event.currentTarget as HTMLElement;
    handle.focus();
    handle.setPointerCapture?.(event.pointerId);
    const rect = panel.getBoundingClientRect();
    this.resizing.set({ id, pointerId: event.pointerId, start, startX: event.clientX, startY: event.clientY, width: rect.width, height: rect.height });
  }

  protected resizeMove(event: PointerEvent) {
    const r = this.resizing();
    const m = this.metrics();
    if (!r || r.pointerId !== event.pointerId || !m) return;
    const w = widthFor(r.width + event.clientX - r.startX, m.colW, m.gapX);
    const h = cellsFor(r.height + event.clientY - r.startY, m.rowH, m.gapY, MAX_ROWS);
    const current = this.cellOf(r.id);
    if (current && (current.w !== w || current.h !== h)) this.draft.set(place(r.start, r.id, { w, h }));
  }

  protected endResize(event: PointerEvent) {
    if (this.resizing()?.pointerId === event.pointerId) this.resizing.set(null);
  }

  /** Keyboard resizing on the corner handle: left/right step through the widths, up/down change the height. */
  protected resizeKey(event: KeyboardEvent, id: string) {
    const step = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
    const p = this.cellOf(id);
    const draft = this.draft();
    if (!step || !p || !draft) return;
    event.preventDefault();
    const w = step[0] ? stepWidth(p.w, step[0] as 1 | -1) : p.w;
    this.draft.set(place(draft, id, { w, h: p.h + step[1] }));
  }

  /** Asked once, apart from the overview: media servers can be slow, and plays don't raise events here. */
  private async loadPlayed() {
    try {
      const played = await this.api.recentlyPlayed();
      this.played.set(played?.enabled ? played.items : null);
    } catch {
      // No tab when the media servers can't be read.
    }
  }

  protected total(segments: Segment[]): number {
    return segments.reduce((s, x) => s + x.value, 0);
  }

  protected segmentsLabel(segments: Segment[]): string {
    return segments.map(s => `${s.label}: ${s.value}`).join(', ');
  }

  protected percent(value: number, total: number): number {
    return total > 0 ? (value / total) * 100 : 0;
  }

  protected resolutionLabel(resolution: number): string {
    return resolution > 0 ? `${resolution}p` : 'Unknown';
  }
}
