import { DashboardPanelLayout, DashboardPanelSize } from '../../core/models';

/** Panels of the dashboard. Their ids are what the server stores for each user. */
export type PanelId = 'overview' | 'downloads' | 'activity' | 'upcoming' | 'library' | 'users' | 'requests' | 'recent';

export interface PanelDefinition { id: PanelId; title: string; size: DashboardPanelSize; }

/** Every panel in its default order and size, which is the layout of a user who never customised it. */
export const PANELS: readonly PanelDefinition[] = [
  { id: 'overview', title: 'Overview', size: 'Large' },
  { id: 'downloads', title: 'Downloads', size: 'Medium' },
  { id: 'activity', title: 'Last 7 days', size: 'Small' },
  { id: 'upcoming', title: 'Upcoming', size: 'Large' },
  { id: 'library', title: 'Library', size: 'Medium' },
  { id: 'users', title: 'Users', size: 'Small' },
  { id: 'requests', title: 'Requests', size: 'Medium' },
  { id: 'recent', title: 'Recently', size: 'Small' },
];

export const SIZES: readonly { size: DashboardPanelSize; label: string; title: string }[] = [
  { size: 'Small', label: 'S', title: 'One column' },
  { size: 'Medium', label: 'M', title: 'Two columns' },
  { size: 'Large', label: 'L', title: 'Full width' },
];

/** Grid columns a panel spans on wide screens; narrower screens show one panel per row. */
export const SIZE_CLASS: Record<DashboardPanelSize, string> = {
  Small: 'xl:col-span-1',
  Medium: 'xl:col-span-2',
  Large: 'xl:col-span-3',
};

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
