import { DashboardPanelLayout, DashboardPanelSize } from '../../core/models';

/** Panels of the dashboard. Their ids are what the server stores for each user. */
export type PanelId = 'overview' | 'downloads' | 'activity' | 'transcoding' | 'upcoming' | 'library' | 'users' | 'requests' | 'recent';

export interface PanelDefinition { id: PanelId; title: string; size: DashboardPanelSize; }

/** Every panel in its default order and size, which is the layout of a user who never customised it. */
export const PANELS: readonly PanelDefinition[] = [
  { id: 'overview', title: 'Overview', size: 'Large' },
  { id: 'downloads', title: 'Downloads', size: 'Medium' },
  { id: 'activity', title: 'Last 7 days', size: 'Small' },
  { id: 'transcoding', title: 'Re-encoding', size: 'Large' },
  { id: 'upcoming', title: 'Upcoming', size: 'Large' },
  { id: 'library', title: 'Library', size: 'Medium' },
  { id: 'users', title: 'Users', size: 'Small' },
  { id: 'requests', title: 'Requests', size: 'Medium' },
  { id: 'recent', title: 'Recently', size: 'Small' },
];

export const SIZES: readonly { size: DashboardPanelSize; title: string }[] = [
  { size: 'Small', title: 'One column' },
  { size: 'Medium', title: 'Two columns' },
  { size: 'Large', title: 'Full width' },
];

/** Grid columns a panel spans on wide screens; narrower screens show one panel per row. */
export const SIZE_CLASS: Record<DashboardPanelSize, string> = {
  Small: 'xl:col-span-1',
  Medium: 'xl:col-span-2',
  Large: 'xl:col-span-3',
};

/** Grid columns each size spans on wide screens. */
export const SIZE_SPAN: Record<DashboardPanelSize, number> = { Small: 1, Medium: 2, Large: 3 };

export function sizeForSpan(span: number): DashboardPanelSize {
  return span <= 1 ? 'Small' : span === 2 ? 'Medium' : 'Large';
}

export function sizeTitle(size: DashboardPanelSize): string {
  return SIZES.find(s => s.size === size)!.title;
}

/**
 * Columns a panel being resized to `width` pixels should span in a grid `gridWidth`
 * wide with `gap` pixels between columns: the nearest whole number of columns, from 1 to all of them.
 */
export function spanForWidth(width: number, gridWidth: number, gap: number, columns = 3): number {
  const column = (gridWidth - gap * (columns - 1)) / columns;
  if (!(column > 0)) return 1;
  return Math.min(columns, Math.max(1, Math.round((width + gap) / (column + gap))));
}

const TITLES = new Map(PANELS.map(p => [p.id as string, p.title]));

export function panelTitle(id: string): string {
  return TITLES.get(id) ?? id;
}

export function defaultLayout(): DashboardPanelLayout[] {
  return PANELS.map(p => ({ id: p.id, size: p.size, hidden: false }));
}

/**
 * The saved layout made whole: panels this version doesn't know are dropped, repeats and bad sizes ignored, and panels
 * added since it was saved are appended with their defaults, so an old or odd layout never breaks the page.
 */
export function normalizeLayout(saved: readonly DashboardPanelLayout[] | null | undefined): DashboardPanelLayout[] {
  if (!saved?.length) return defaultLayout();
  const sizes = new Set(SIZES.map(s => s.size));
  const seen = new Set<string>();
  const panels: DashboardPanelLayout[] = [];
  for (const p of saved) {
    if (!TITLES.has(p.id) || seen.has(p.id)) continue;
    seen.add(p.id);
    const fallback = PANELS.find(d => d.id === p.id)!.size;
    panels.push({ id: p.id, size: sizes.has(p.size) ? p.size : fallback, hidden: !!p.hidden });
  }
  for (const d of PANELS) if (!seen.has(d.id)) panels.push({ id: d.id, size: d.size, hidden: false });
  return panels;
}
