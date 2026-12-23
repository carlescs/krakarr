import { DashboardPanelLayout, DashboardPanelSize } from '../../core/models';

/** Panels of the dashboard. Their ids are what the server stores for each user. */
export type PanelId = 'chart' | 'needs' | 'overview' | 'downloads' | 'activity' | 'transcoding' | 'upcoming' | 'library' | 'users' | 'requests' | 'recent';

/**
 * Units across the grid on wide screens. Panels are a third, a half, two thirds or the whole of it, so a row holds three
 * thirds, two halves, a third and two thirds, or one panel.
 */
export const GRID = 6;
/** Widths a panel can have, in units: 1/3, 1/2, 2/3 and full. */
export const WIDTHS: readonly number[] = [2, 3, 4, 6];
/**
 * Where a panel `w` units wide can start: at the left, a third, the half or two thirds, as long as it still fits, so a
 * third can follow a half and a half a third.
 */
export function startsFor(w: number): number[] {
  return [0, 2, 3, 4].filter(s => s + w <= GRID);
}
/** The most rows one panel can span. */
export const MAX_ROWS = 3;

/** A panel placed on the grid: column and row from 0, width in units and height in rows. */
export interface GridPanel { id: string; x: number; y: number; w: number; h: number; hidden: boolean; }

export interface PanelDefinition { id: PanelId; title: string; x: number; y: number; w: number; h: number; hidden?: boolean; }

/** Every panel with its default place and size: the layout of a user who never customised it. */
export const PANELS: readonly PanelDefinition[] = [
  { id: 'chart', title: 'On the way', x: 0, y: 0, w: 6, h: 3 },
  { id: 'recent', title: 'Recently', x: 0, y: 3, w: 4, h: 2 },
  { id: 'needs', title: 'Needs you', x: 4, y: 3, w: 2, h: 1 },
  { id: 'activity', title: 'Last 7 days', x: 4, y: 4, w: 2, h: 1 },
  { id: 'upcoming', title: 'Upcoming', x: 0, y: 5, w: 6, h: 2 },
  { id: 'transcoding', title: 'Re-encoding', x: 0, y: 7, w: 6, h: 1 },
  { id: 'library', title: 'Library', x: 0, y: 8, w: 4, h: 2 },
  { id: 'users', title: 'Users', x: 4, y: 8, w: 2, h: 1 },
  { id: 'requests', title: 'Requests', x: 4, y: 9, w: 2, h: 1 },
  // Plain figures the chart already draws: off until someone wants them.
  { id: 'overview', title: 'Overview', x: 0, y: 10, w: 6, h: 1, hidden: true },
  { id: 'downloads', title: 'Downloads', x: 0, y: 11, w: 4, h: 2, hidden: true },
];

const DEFINITIONS = new Map(PANELS.map(p => [p.id as string, p]));

export function panelTitle(id: string): string {
  return DEFINITIONS.get(id)?.title ?? id;
}

const WIDTH_NAMES: Record<number, string> = { 2: 'One third', 3: 'Half', 4: 'Two thirds', 6: 'Full width' };
const HEIGHTS = ['short', 'medium', 'tall'];

/** "Two thirds, tall". */
export function sizeLabel(p: { w: number; h: number }): string {
  const width = WIDTH_NAMES[p.w] ?? `${p.w} units`;
  return `${width}, ${HEIGHTS[p.h - 1]}`;
}

/** Units each size of layouts saved before panels had a height spanned. */
const LEGACY_SPAN: Record<DashboardPanelSize, number> = { Small: 2, Medium: 4, Large: 6 };
/** Units of the grid a layout's places are in when it does not say: the three columns of the first free grid. */
const LEGACY_GRID = 3;

/** The allowed width nearest to `w` units (the wider on a tie). */
export function snapWidth(w: number): number {
  return nearest(WIDTHS, w);
}

/** The allowed start nearest to `x` for a panel `w` units wide, keeping it on the grid. */
export function snapX(x: number, w: number): number {
  return nearest(startsFor(w), x);
}

/** The next wider (`step` 1) or narrower (-1) width, staying at the ends. */
export function stepWidth(w: number, step: 1 | -1): number {
  const i = WIDTHS.indexOf(snapWidth(w));
  return WIDTHS[Math.min(WIDTHS.length - 1, Math.max(0, i + step))];
}

/** The next start to the right (`step` 1) or left (-1) for a panel `w` units wide, staying on the grid. */
export function stepX(x: number, w: number, step: 1 | -1): number {
  const starts = startsFor(w);
  const i = starts.indexOf(snapX(x, w));
  return starts[Math.min(starts.length - 1, Math.max(0, i + step))];
}

/** Width of a panel being resized to `size` pixels, units being `unit` pixels with `gap` pixels between them. */
export function widthFor(size: number, unit: number, gap: number): number {
  if (!(unit > 0)) return WIDTHS[0];
  return snapWidth((size + gap) / (unit + gap));
}

function nearest(values: readonly number[], target: number): number {
  return values.reduce((best, v) => (Math.abs(v - target) < Math.abs(best - target) || (Math.abs(v - target) === Math.abs(best - target) && v > best) ? v : best));
}

/**
 * Cells a panel being resized to `size` pixels should span, cells being `cell` pixels with `gap` pixels between them:
 * the nearest whole number, from 1 to `max`.
 */
export function cellsFor(size: number, cell: number, gap: number, max: number): number {
  if (!(cell > 0)) return 1;
  return Math.min(max, Math.max(1, Math.round((size + gap) / (cell + gap))));
}

export function collides(a: GridPanel, b: GridPanel): boolean {
  return a.id !== b.id && a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
}

/** Top to bottom, then left to right: the order panels are read in, and stacked in on narrow screens. */
export function byPosition(a: GridPanel, b: GridPanel): number {
  return a.y - b.y || a.x - b.x;
}

/**
 * Slides every panel up as far as it goes, so the grid has no holes. Panels are taken top to bottom, so the one above
 * keeps its place. A panel overlapping one already placed is put below it.
 */
export function compact(panels: readonly GridPanel[]): GridPanel[] {
  const placed: GridPanel[] = [];
  for (const p of [...panels].sort(byPosition)) {
    const item = { ...p };
    while (placed.some(o => collides(item, o))) item.y++;
    while (item.y > 0 && !placed.some(o => collides({ ...item, y: item.y - 1 }, o))) item.y--;
    placed.push(item);
  }
  return placed;
}

/** Moves panels that overlap `moved` below it, and in turn those that they now overlap. */
function pushDown(panels: GridPanel[], moved: GridPanel): void {
  for (const other of [...panels].sort(byPosition)) {
    if (other.id === moved.id || !collides(other, moved)) continue;
    other.y = moved.y + moved.h;
    pushDown(panels, other);
  }
}

/** Places a panel at `x`/`y` with `w`/`h` (each clamped to the grid), pushes what it lands on down, then compacts. */
export function place(panels: readonly GridPanel[], id: string, cell: Partial<Pick<GridPanel, 'x' | 'y' | 'w' | 'h'>>): GridPanel[] {
  const next = panels.map(p => ({ ...p }));
  const item = next.find(p => p.id === id);
  if (!item) return next;
  item.w = snapWidth(cell.w ?? item.w);
  item.h = clamp(cell.h ?? item.h, 1, MAX_ROWS);
  item.x = snapX(cell.x ?? item.x, item.w);
  const from = item.y;
  item.y = Math.max(0, cell.y ?? item.y);
  if (item.y > from) {
    // Moving down onto a panel swaps them: that panel goes above, where it fits, rather than below (from where it
    // would float straight back up and undo the move).
    for (const other of next.filter(o => collides(o, item)).sort(byPosition)) {
      const above = { ...other, y: item.y - other.h };
      if (above.y >= 0 && !next.some(o => o.id !== other.id && collides(above, o))) other.y = above.y;
    }
  }
  // Ahead of the panels it lands on, so compacting keeps it where it was dropped.
  pushDown(next, item);
  return compact(next);
}

/** Puts a panel back on the grid, below everything else. */
export function showPanel(panels: readonly GridPanel[], id: string): GridPanel[] {
  const bottom = Math.max(0, ...panels.filter(p => !p.hidden && p.id !== id).map(p => p.y + p.h));
  return compact(panels.map(p => (p.id === id ? { ...p, hidden: false, x: 0, y: bottom } : p)));
}

export function hidePanel(panels: readonly GridPanel[], id: string): GridPanel[] {
  return panels.map(p => (p.id === id ? { ...p, hidden: true } : p));
}

/** The panels shown on the grid, compacted, so hidden or empty panels leave no hole. */
export function visibleLayout(panels: readonly GridPanel[], exclude: ReadonlySet<string> = new Set()): GridPanel[] {
  return compact(panels.filter(p => !p.hidden && !exclude.has(p.id)));
}

export function defaultLayout(): GridPanel[] {
  return compact(PANELS.map(({ id, x, y, w, h, hidden }) => ({ id, x, y, w, h, hidden: !!hidden })));
}

/**
 * The saved layout made whole: panels this version doesn't know are dropped, repeats ignored and sizes kept on the
 * grid. `columns` is the grid the places were saved on (missing for the first, three-column grid). Layouts from before panels had a place (only a width) are laid out in their order. Panels added since go at
 * the bottom with their default size. The result never overlaps, so an old or odd layout never breaks the page.
 */
export function normalizeLayout(saved: readonly DashboardPanelLayout[] | null | undefined, columns?: number | null): GridPanel[] {
  if (!saved?.length) return defaultLayout();
  const known = saved.filter((p, i) => DEFINITIONS.has(p.id) && saved.findIndex(q => q.id === p.id) === i);
  // Layouts from before panels had a place are an ordered list of widths: lay them out in rows, as the old grid did.
  const legacy = known.some(p => !(isInt(p.x) && isInt(p.y) && isInt(p.w) && isInt(p.h)));
  const panels: GridPanel[] = known.map(p => {
    const def = DEFINITIONS.get(p.id)!;
    if (legacy) return { id: p.id, x: 0, y: 0, w: p.size ? LEGACY_SPAN[p.size] ?? def.w : def.w, h: def.h, hidden: !!p.hidden };
    // Places saved on a grid of fewer units (the first free grid had three columns) are scaled to this one.
    const scale = GRID / (columns && columns > 0 ? columns : LEGACY_GRID);
    const w = snapWidth(p.w! * scale);
    return { id: p.id, x: snapX(p.x! * scale, w), y: Math.max(0, p.y!), w, h: clamp(p.h!, 1, MAX_ROWS), hidden: !!p.hidden };
  });
  if (legacy) flow(panels);
  // Panels added since the layout was saved go at the bottom.
  const end = Math.max(0, ...panels.map(p => p.y + p.h));
  for (const def of PANELS) if (!known.some(p => p.id === def.id)) panels.push({ id: def.id, x: 0, y: end, w: def.w, h: def.h, hidden: !!def.hidden });
  return settle(panels);
}

/** Lays legacy panels left to right in rows, wrapping when a row is full, like the old grid. */
function flow(panels: GridPanel[]): void {
  let x = 0, y = 0, rowHeight = 0;
  for (const p of panels) {
    if (x + p.w > GRID) { y += rowHeight; x = 0; rowHeight = 0; }
    p.x = x; p.y = y;
    x += p.w; rowHeight = Math.max(rowHeight, p.h);
  }
}

/** Removes overlaps and holes; hidden panels keep their values but take no room. */
function settle(panels: GridPanel[]): GridPanel[] {
  const shown = compact(panels.filter(p => !p.hidden));
  const byId = new Map(shown.map(p => [p.id, p]));
  return panels.map(p => byId.get(p.id) ?? p);
}

/** What is stored for the user: every panel with its place and size. */
export function toSaved(panels: readonly GridPanel[]): DashboardPanelLayout[] {
  return panels.map(({ id, x, y, w, h, hidden }) => ({ id, x, y, w, h, hidden }));
}

export function sameLayout(a: readonly GridPanel[], b: readonly GridPanel[]): boolean {
  const key = (l: readonly GridPanel[]) => JSON.stringify([...l].sort((p, q) => p.id.localeCompare(q.id)));
  return key(a) === key(b);
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, Math.round(value)));
}

function isInt(value: unknown): value is number {
  return typeof value === 'number' && Number.isInteger(value);
}
