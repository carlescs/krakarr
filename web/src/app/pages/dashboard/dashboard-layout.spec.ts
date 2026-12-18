import { describe, expect, it } from 'vitest';
import { DashboardPanelLayout } from '../../core/models';
import {
  GridPanel, PANELS, cellsFor, collides, compact, defaultLayout, hidePanel, normalizeLayout, place, showPanel, sizeLabel, visibleLayout,
} from './dashboard-layout';

const panel = (id: string, x: number, y: number, w: number, h: number, hidden = false): GridPanel => ({ id, x, y, w, h, hidden });
const at = (layout: GridPanel[], id: string) => {
  const p = layout.find(q => q.id === id)!;
  return [p.x, p.y, p.w, p.h];
};
const noOverlaps = (layout: GridPanel[]) => {
  const shown = layout.filter(p => !p.hidden);
  return shown.every(a => shown.every(b => !collides(a, b)));
};

describe('compact', () => {
  it('floats panels up into the holes above them', () => {
    const layout = compact([panel('a', 0, 0, 2, 2), panel('b', 2, 3, 1, 1), panel('c', 0, 5, 3, 1)]);
    expect(at(layout, 'b')).toEqual([2, 0, 1, 1]);
    expect(at(layout, 'c')).toEqual([0, 2, 3, 1]);
  });

  it('stacks short panels next to a tall one', () => {
    const layout = compact([panel('tall', 0, 0, 2, 3), panel('s1', 2, 0, 1, 1), panel('s2', 2, 4, 1, 1), panel('s3', 2, 9, 1, 1)]);
    expect([at(layout, 's1')[1], at(layout, 's2')[1], at(layout, 's3')[1]]).toEqual([0, 1, 2]);
  });

  it('moves overlapping panels below', () => {
    const layout = compact([panel('a', 0, 0, 3, 1), panel('b', 0, 0, 1, 1)]);
    expect(noOverlaps(layout)).toBe(true);
    expect(at(layout, 'b')).toEqual([0, 1, 1, 1]);
  });
});

describe('place', () => {
  const base = () => compact([panel('wide', 0, 0, 3, 1), panel('big', 0, 1, 2, 2), panel('s1', 2, 1, 1, 1), panel('s2', 2, 2, 1, 1)]);

  it('pushes the panels it lands on down', () => {
    const layout = place(base(), 's2', { x: 0, y: 0 });
    expect(at(layout, 's2')).toEqual([0, 0, 1, 1]);
    expect(at(layout, 'wide')[1]).toBe(1);
    expect(noOverlaps(layout)).toBe(true);
  });

  it('swaps with the panel below when moved down onto it', () => {
    const layout = place(base(), 's1', { x: 2, y: 2 });
    expect(at(layout, 's2')).toEqual([2, 1, 1, 1]);
    expect(at(layout, 's1')).toEqual([2, 2, 1, 1]);
  });

  it('moves a panel below the others when dropped past them', () => {
    const layout = place(base(), 'wide', { x: 0, y: 3 });
    expect(at(layout, 'big')[1]).toBe(0);
    expect(at(layout, 'wide')).toEqual([0, 2, 3, 1]);
  });

  it('resizes within the grid and keeps panels apart', () => {
    let layout = place(base(), 's1', { w: 3, h: 2 });
    expect(at(layout, 's1')).toEqual([0, 1, 3, 2]); // shifted left to fit
    expect(noOverlaps(layout)).toBe(true);
    layout = place(layout, 's1', { w: 9, h: 9 });
    expect(at(layout, 's1').slice(2)).toEqual([3, 3]);
    layout = place(layout, 's1', { w: 0, h: 0 });
    expect(at(layout, 's1').slice(2)).toEqual([1, 1]);
  });
});

describe('showing and hiding', () => {
  it('closes the hole a hidden panel leaves and puts a shown one at the bottom', () => {
    const layout = compact([panel('a', 0, 0, 3, 1), panel('b', 0, 1, 3, 1), panel('c', 0, 2, 3, 1)]);
    const hidden = hidePanel(layout, 'a');
    expect(at(visibleLayout(hidden), 'b')[1]).toBe(0);
    const shown = showPanel(visibleLayout(hidden).concat(hidden.filter(p => p.hidden)), 'a');
    expect(at(shown, 'a')[1]).toBe(2);
  });

  it('leaves out panels with nothing to show', () => {
    const layout = visibleLayout(compact([panel('a', 0, 0, 3, 1), panel('b', 0, 1, 3, 1)]), new Set(['a']));
    expect(layout.map(p => p.id)).toEqual(['b']);
    expect(at(layout, 'b')[1]).toBe(0);
  });
});

describe('normalizeLayout', () => {
  it('uses the default layout when nothing is saved', () => {
    expect(normalizeLayout([])).toEqual(defaultLayout());
    expect(normalizeLayout(null)).toEqual(defaultLayout());
    expect(defaultLayout().map(p => p.id).sort()).toEqual(PANELS.map(p => p.id).sort());
    expect(noOverlaps(defaultLayout())).toBe(true);
  });

  it('keeps saved places, clamps odd values, drops unknown and repeated panels and appends new ones', () => {
    const saved: DashboardPanelLayout[] = [
      { id: 'users', x: 0, y: 0, w: 3, h: 3, hidden: false },
      { id: 'weather', x: 0, y: 0, w: 1, h: 1, hidden: false },
      { id: 'users', x: 1, y: 1, w: 1, h: 1, hidden: false },
      { id: 'library', x: 2, y: 0, w: 2, h: 7, hidden: true },
    ];
    const layout = normalizeLayout(saved);
    expect(at(layout, 'users')).toEqual([0, 0, 3, 3]);
    expect(at(layout, 'library')).toEqual([1, 0, 2, 3]);
    expect(layout.find(p => p.id === 'library')!.hidden).toBe(true);
    expect(layout.some(p => p.id === 'weather')).toBe(false);
    expect(layout).toHaveLength(PANELS.length);
    expect(noOverlaps(layout)).toBe(true);
    // Panels missing from the layout come below it.
    expect(Math.min(...layout.filter(p => p.id !== 'users' && !p.hidden).map(p => p.y))).toBe(3);
  });

  it('lays out layouts saved with widths only in their order', () => {
    const layout = normalizeLayout([
      { id: 'downloads', size: 'Medium', hidden: false },
      { id: 'activity', size: 'Small', hidden: false },
      { id: 'overview', size: 'Large', hidden: false },
    ]);
    expect(at(layout, 'downloads').slice(0, 3)).toEqual([0, 0, 2]);
    expect(at(layout, 'activity').slice(0, 3)).toEqual([2, 0, 1]);
    expect(at(layout, 'overview')[2]).toBe(3);
    expect(noOverlaps(layout)).toBe(true);
  });
});

describe('cellsFor', () => {
  // Cells of 320px with 20px gaps: one cell 320px, two 660px, three 1000px.
  const cells = (size: number) => cellsFor(size, 320, 20, 3);

  it('snaps to the nearest number of cells', () => {
    expect(cells(320)).toBe(1);
    expect(cells(489)).toBe(1);
    expect(cells(491)).toBe(2);
    expect(cells(829)).toBe(2);
    expect(cells(831)).toBe(3);
  });

  it('stays between one cell and the most allowed', () => {
    expect(cells(-200)).toBe(1);
    expect(cells(5000)).toBe(3);
    expect(cellsFor(300, 0, 0, 3)).toBe(1);
  });
});

it('describes a size', () => {
  expect(sizeLabel({ w: 2, h: 3 })).toBe('Two columns, tall');
});
