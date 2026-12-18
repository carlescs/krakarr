import { DashboardPanelLayout, DashboardPanelSize } from '../../core/models';

/** Panels of the dashboard. Their ids are what the server stores for each user. */
export type PanelId = 'overview' | 'downloads' | 'activity' | 'transcoding' | 'upcoming' | 'library' | 'users' | 'requests' | 'recent';

/** Columns of the grid on wide screens, and the most columns and rows one panel can span. */
export const COLUMNS = 3;
export const MAX_ROWS = 3;

/** A panel placed on the grid: column and row from 0, width and height in cells. */
export interface GridPanel { id: string; x: number; y: number; w: number; h: number; hidden: boolean; }

export interface PanelDefinition { id: PanelId; title: string; x: number; y: number; w: number; h: number; }

/** Every panel with its default place and size: the layout of a user who never customised it. */
export const PANELS: readonly PanelDefinition[] = [
  { id: 'overview', title: 'Overview', x: 0, y: 0, w: 3, h: 1 },
  { id: 'downloads', title: 'Downloads', x: 0, y: 1, w: 2, h: 2 },
  { id: 'activity', title: 'Last 7 days', x: 2, y: 1, w: 1, h: 1 },
  { id: 'users', title: 'Users', x: 2, y: 2, w: 1, h: 1 },
  { id: 'transcoding', title: 'Re-encoding', x: 0, y: 3, w: 3, h: 1 },
  { id: 'upcoming', title: 'Upcoming', x: 0, y: 4, w: 3, h: 2 },
  { id: 'library', title: 'Library', x: 0, y: 6, w: 2, h: 2 },
  { id: 'recent', title: 'Recently', x: 2, y: 6, w: 1, h: 3 },
  { id: 'requests', title: 'Requests', x: 0, y: 8, w: 2, h: 1 },
];

const DEFINITIONS = new Map(PANELS.map(p => [p.id as string, p]));

export function panelTitle(id: string): string {
  return DEFINITIONS.get(id)?.title ?? id;
}

const WIDTHS = ['One column', 'Two columns', 'Full width'];
const HEIGHTS = ['short', 'medium', 'tall'];

/** "Two columns, tall". */
export function sizeLabel(p: { w: number; h: number }): string {
  return `${WIDTHS[p.w - 1]}, ${HEIGHTS[p.h - 1]}`;
}

/** Columns each size of layouts saved before panels had a height spanned. */
const LEGACY_SPAN: Record<DashboardPanelSize, number> = { Small: 1, Medium: 2, Large: 3 };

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
  item.w = clamp(cell.w ?? item.w, 1, COLUMNS);
  item.h = clamp(cell.h ?? item.h, 1, MAX_ROWS);
  item.x = clamp(cell.x ?? item.x, 0, COLUMNS - item.w);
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
  return compact(PANELS.map(({ id, x, y, w, h }) => ({ id, x, y, w, h, hidden: false })));
}

/**
 * The saved layout made whole: panels this version doesn't know are dropped, repeats ignored and sizes kept on the
 * grid. Layouts from before panels had a place (only a width) are laid out in their order. Panels added since go at
 * the bottom with their default size. The result never overlaps, so an old or odd layout never breaks the page.
 */
export function normalizeLayout(saved: readonly DashboardPanelLayout[] | null | undefined): GridPanel[] {
  if (!saved?.length) return defaultLayout();
  const known = saved.filter((p, i) => DEFINITIONS.has(p.id) && saved.findIndex(q => q.id === p.id) === i);
  // Layouts from before panels had a place are an ordered list of widths: lay them out in rows, as the old grid did.
  const legacy = known.some(p => !(isInt(p.x) && isInt(p.y) && isInt(p.w) && isInt(p.h)));
  const panels: GridPanel[] = known.map(p => {
    const def = DEFINITIONS.get(p.id)!;
    if (legacy) return { id: p.id, x: 0, y: 0, w: p.size ? LEGACY_SPAN[p.size] ?? def.w : def.w, h: def.h, hidden: !!p.hidden };
    const w = clamp(p.w!, 1, COLUMNS);
    return { id: p.id, x: clamp(p.x!, 0, COLUMNS - w), y: Math.max(0, p.y!), w, h: clamp(p.h!, 1, MAX_ROWS), hidden: !!p.hidden };
  });
  if (legacy) flow(panels);
  // Panels added since the layout was saved go at the bottom.
  const end = Math.max(0, ...panels.map(p => p.y + p.h));
  for (const def of PANELS) if (!known.some(p => p.id === def.id)) panels.push({ id: def.id, x: 0, y: end, w: def.w, h: def.h, hidden: false });
  return settle(panels);
}

/** Lays legacy panels left to right in rows, wrapping when a row is full, like the old grid. */
function flow(panels: GridPanel[]): void {
  let x = 0, y = 0, rowHeight = 0;
  for (const p of panels) {
    if (x + p.w > COLUMNS) { y += rowHeight; x = 0; rowHeight = 0; }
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
