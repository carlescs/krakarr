import { describe, expect, it } from 'vitest';
import { DashboardPanelLayout } from '../../core/models';
import { PANELS, SIZE_SPAN, defaultLayout, normalizeLayout, sizeForSpan, spanForWidth } from './dashboard-layout';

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

describe('spanForWidth', () => {
  // A 1000px grid with 20px gaps: columns of 320px, two columns 660px, three 1000px.
  const span = (width: number) => spanForWidth(width, 1000, 20);

  it('snaps to the nearest column count', () => {
    expect(span(320)).toBe(1);
    expect(span(489)).toBe(1);
    expect(span(491)).toBe(2);
    expect(span(660)).toBe(2);
    expect(span(829)).toBe(2);
    expect(span(831)).toBe(3);
  });

  it('stays between one column and all of them', () => {
    expect(span(-200)).toBe(1);
    expect(span(5000)).toBe(3);
    expect(spanForWidth(300, 0, 0)).toBe(1);
  });

  it('maps sizes to spans and back', () => {
    for (const [size, n] of Object.entries(SIZE_SPAN)) expect(sizeForSpan(n)).toBe(size);
  });
});
