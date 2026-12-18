import { Component, DestroyRef, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NgTemplateOutlet } from '@angular/common';
import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDragPlaceholder, CdkDropList, moveItemInArray } from '@angular/cdk/drag-drop';
import { RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Dialogs } from '../../core/dialogs';
import { Events } from '../../core/events';
import { AgoPipe, BytesPipe, DurationPipe, SpeedPipe } from '../../core/format';
import { DashboardPanelLayout, DashboardPanelSize, DashboardRecent, DashboardStats, DownloadState, RootFolder } from '../../core/models';
import { Poster } from '../../shared/poster/poster';
import { Progress } from '../../shared/progress/progress';
import { StateBadge } from '../../shared/state-badge/state-badge';
import { Recent } from './recent/recent';
import { DashboardTranscoding } from './transcoding/transcoding';
import { Upcoming } from './upcoming/upcoming';
import { SIZE_CLASS, SIZE_SPAN, defaultLayout, normalizeLayout, panelTitle, sizeForSpan, sizeTitle, spanForWidth } from './dashboard-layout';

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
  imports: [NgTemplateOutlet, RouterLink, CdkDropList, CdkDrag, CdkDragHandle, CdkDragPlaceholder, BytesPipe, SpeedPipe, DurationPipe, AgoPipe, Poster, Progress, StateBadge, Recent, Upcoming, DashboardTranscoding],
  templateUrl: './dashboard.html',
  styleUrl: './dashboard.scss',
})
export class DashboardPage implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly dialogs = inject(Dialogs);

  protected readonly stats = signal<DashboardStats | null>(null);
  protected readonly rootFolders = signal<RootFolder[]>([]);
  protected readonly error = signal<string | null>(null);
  /** Titles played last on the media servers; null while loading or when none is set up to report play status. */
  protected readonly played = signal<DashboardRecent[] | null>(null);

  // Layout: the user's own order, sizes and hidden panels, saved on the server.
  protected readonly sizeClass = SIZE_CLASS;
  protected readonly sizeSpan = SIZE_SPAN;
  protected readonly panelTitle = panelTitle;
  protected readonly sizeTitle = sizeTitle;
  private readonly grid = viewChild<ElementRef<HTMLElement>>('grid');
  /** The panel whose resize handle is being dragged, and the geometry measured when the drag began. */
  protected readonly resizing = signal<{ id: string; pointerId: number; startX: number; startWidth: number; gridWidth: number; gap: number } | null>(null);
  /** The saved layout; null until it is known, so panels don't jump around once it arrives. */
  protected readonly layout = signal<DashboardPanelLayout[] | null>(null);
  /** The layout being edited; null outside edit mode. */
  protected readonly draft = signal<DashboardPanelLayout[] | null>(null);
  protected readonly editing = computed(() => this.draft() !== null);
  protected readonly saving = signal(false);
  /** What the grid shows: every panel while editing (hidden ones dimmed), else only the visible ones. */
  protected readonly panels = computed(() => this.draft() ?? (this.layout() ?? []).filter(p => !p.hidden));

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
      this.layout.set(normalizeLayout((await this.api.dashboardLayout()).panels));
    } catch {
      this.layout.set(defaultLayout()); // The page still works with the default.
    }
  }

  protected customize() {
    this.draft.set((this.layout() ?? defaultLayout()).map(p => ({ ...p })));
  }

  protected cancelEdit() {
    this.resizing.set(null);
    this.draft.set(null);
  }

  protected async saveLayout() {
    const panels = this.draft();
    if (!panels || this.saving()) return;
    this.saving.set(true);
    try {
      await this.api.saveDashboardLayout(panels);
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

  protected drop(event: CdkDragDrop<unknown>) {
    this.move(event.previousIndex, event.currentIndex);
  }

  /** Moves a panel within the draft; also what the earlier/later buttons do for keyboard and touch users. */
  protected move(from: number, to: number) {
    const panels = this.draft();
    if (!panels || to < 0 || to >= panels.length || from === to) return;
    const next = [...panels];
    moveItemInArray(next, from, to);
    this.draft.set(next);
  }

  protected resize(id: string, size: DashboardPanelSize) {
    this.draft.update(panels => panels?.map(p => (p.id === id ? { ...p, size } : p)) ?? null);
  }

  /** Starts dragging a panel's resize handle; widths are measured once, so the maths holds while the panel reflows. */
  protected startResize(event: PointerEvent, id: string, panel: HTMLElement) {
    const grid = this.grid()?.nativeElement;
    if (!grid || !this.editing() || event.button !== 0) return;
    event.preventDefault();
    event.stopPropagation(); // never a move of the panel
    const handle = event.currentTarget as HTMLElement;
    handle.focus();
    handle.setPointerCapture?.(event.pointerId);
    this.resizing.set({
      id,
      pointerId: event.pointerId,
      startX: event.clientX,
      startWidth: panel.getBoundingClientRect().width,
      gridWidth: grid.getBoundingClientRect().width,
      gap: Number.parseFloat(getComputedStyle(grid).columnGap) || 0,
    });
  }

  /** Snaps the panel to the column count nearest to where the handle is; the grid reflows as the preview. */
  protected resizeMove(event: PointerEvent) {
    const r = this.resizing();
    if (!r || r.pointerId !== event.pointerId) return;
    const size = sizeForSpan(spanForWidth(r.startWidth + event.clientX - r.startX, r.gridWidth, r.gap));
    if (this.draft()?.find(p => p.id === r.id)?.size !== size) this.resize(r.id, size);
  }

  protected endResize(event: PointerEvent) {
    if (this.resizing()?.pointerId === event.pointerId) this.resizing.set(null);
  }

  /** Keyboard resizing on the handle: arrows by one column, Home/End to the narrowest/widest. */
  protected resizeKey(event: KeyboardEvent, id: string, size: DashboardPanelSize) {
    const span = SIZE_SPAN[size];
    const next = { ArrowRight: span + 1, ArrowUp: span + 1, ArrowLeft: span - 1, ArrowDown: span - 1, Home: 1, End: 3 }[event.key];
    if (next === undefined) return;
    event.preventDefault();
    this.resize(id, sizeForSpan(Math.min(3, Math.max(1, next))));
  }

  protected toggleHidden(id: string) {
    this.draft.update(panels => panels?.map(p => (p.id === id ? { ...p, hidden: !p.hidden } : p)) ?? null);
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
