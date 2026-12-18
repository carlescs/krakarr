import { describe, expect, it } from 'vitest';
import { DashboardPanelLayout } from '../../core/models';
import { PANELS, defaultLayout, normalizeLayout } from './dashboard-layout';

describe('normalizeLayout', () => {
  it('uses the default layout when nothing is saved', () => {
    expect(normalizeLayout([])).toEqual(defaultLayout());
    expect(normalizeLayout(null)).toEqual(defaultLayout());
    expect(defaultLayout().map(p => p.id)).toEqual(PANELS.map(p => p.id));
  });

  it('keeps the saved order and settings, drops unknown or repeated panels and appends new ones', () => {
    const saved = [
      { id: 'users', size: 'Large', hidden: true },
      { id: 'weather', size: 'Small', hidden: false },
      { id: 'users', size: 'Small', hidden: false },
      { id: 'library', size: 'Huge', hidden: false },
    ] as unknown as DashboardPanelLayout[];
    const layout = normalizeLayout(saved);
    expect(layout[0]).toEqual({ id: 'users', size: 'Large', hidden: true });
    expect(layout[1]).toEqual({ id: 'library', size: 'Medium', hidden: false }); // unknown size: its default
    expect(layout.map(p => p.id)).toEqual(['users', 'library', ...PANELS.map(p => p.id).filter(id => id !== 'users' && id !== 'library')]);
  });
});
