import { describe, expect, it } from 'vitest';
import { DashboardPanelLayout } from '../../core/models';
import {
  GridPanel, PANELS, cellsFor, collides, compact, defaultLayout, hidePanel, normalizeLayout, place, showPanel, sizeLabel, snapWidth, snapX,
  stepWidth, stepX, visibleLayout, widthFor,
} from './dashboard-layout';

// Places are in units of a six-unit grid: widths 2 (a third), 3 (a half), 4 (two thirds) and 6 (full).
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
    const layout = compact([panel('a', 0, 0, 4, 2), panel('b', 4, 3, 2, 1), panel('c', 0, 5, 6, 1)]);
    expect(at(layout, 'b')).toEqual([4, 0, 2, 1]);
    expect(at(layout, 'c')).toEqual([0, 2, 6, 1]);
  });

  it('stacks short panels next to a tall one', () => {
    const layout = compact([panel('tall', 0, 0, 4, 3), panel('s1', 4, 0, 2, 1), panel('s2', 4, 4, 2, 1), panel('s3', 4, 9, 2, 1)]);
    expect([at(layout, 's1')[1], at(layout, 's2')[1], at(layout, 's3')[1]]).toEqual([0, 1, 2]);
  });

  it('moves overlapping panels below', () => {
    const layout = compact([panel('a', 0, 0, 6, 1), panel('b', 0, 0, 2, 1)]);
    expect(noOverlaps(layout)).toBe(true);
    expect(at(layout, 'b')).toEqual([0, 1, 2, 1]);
  });
});

describe('place', () => {
  const base = () => compact([panel('wide', 0, 0, 6, 1), panel('big', 0, 1, 4, 2), panel('s1', 4, 1, 2, 1), panel('s2', 4, 2, 2, 1)]);

  it('pushes the panels it lands on down', () => {
    const layout = place(base(), 's2', { x: 0, y: 0 });
    expect(at(layout, 's2')).toEqual([0, 0, 2, 1]);
    expect(at(layout, 'wide')[1]).toBe(1);
    expect(noOverlaps(layout)).toBe(true);
  });

  it('swaps with the panel below when moved down onto it', () => {
    const layout = place(base(), 's1', { x: 4, y: 2 });
    expect(at(layout, 's2')).toEqual([4, 1, 2, 1]);
    expect(at(layout, 's1')).toEqual([4, 2, 2, 1]);
  });

  it('moves a panel below the others when dropped past them', () => {
    const layout = place(base(), 'wide', { x: 0, y: 3 });
    expect(at(layout, 'big')[1]).toBe(0);
    expect(at(layout, 'wide')).toEqual([0, 2, 6, 1]);
  });

  it('puts a third and a half side by side, in either order', () => {
    const row = (a: GridPanel, b: GridPanel) => compact([a, b]);
    let layout = place(row(panel('half', 0, 0, 3, 1), panel('third', 0, 1, 2, 1)), 'third', { x: 3, y: 0 });
    expect(at(layout, 'third')).toEqual([3, 0, 2, 1]);
    expect(at(layout, 'half')).toEqual([0, 0, 3, 1]);
    layout = place(row(panel('third', 0, 0, 2, 1), panel('half', 0, 1, 3, 1)), 'half', { x: 2, y: 0 });
    expect(at(layout, 'half')).toEqual([2, 0, 3, 1]);
    expect(at(layout, 'third')).toEqual([0, 0, 2, 1]);
    expect(noOverlaps(layout)).toBe(true);
  });

  it('puts two halves side by side', () => {
    let layout = place(base(), 'big', { w: 3 });
    layout = place(layout, 's1', { w: 3, x: 3, y: 1 });
    expect(at(layout, 'big')).toEqual([0, 1, 3, 2]);
    expect(at(layout, 's1')).toEqual([3, 1, 3, 1]);
    expect(noOverlaps(layout)).toBe(true);
  });

  it('snaps sizes and places to thirds and halves, on the grid', () => {
    let layout = place(base(), 's1', { w: 6, h: 2 });
    expect(at(layout, 's1')).toEqual([0, 1, 6, 2]); // shifted left to fit
    expect(noOverlaps(layout)).toBe(true);
    layout = place(layout, 's1', { w: 9, h: 9 });
    expect(at(layout, 's1').slice(2)).toEqual([6, 3]);
    layout = place(layout, 's1', { w: 0, h: 0 });
    expect(at(layout, 's1').slice(2)).toEqual([2, 1]);
    layout = place(layout, 's1', { x: 1, w: 5 });
    expect(at(layout, 's1')[0]).toBe(0);
    expect(at(layout, 's1')[2]).toBe(6);
  });
});

describe('snapping', () => {
  it('snaps widths to a third, a half, two thirds or full', () => {
    expect([0, 1, 2, 2.4, 2.5, 3, 3.6, 4, 5, 7].map(snapWidth)).toEqual([2, 2, 2, 2, 3, 3, 4, 4, 6, 6]);
  });

  it('snaps starts to the left, a third, the half or two thirds, keeping the panel on the grid', () => {
    expect(snapX(1, 2)).toBe(2); // the nearer of 0 and 2 is either: the later wins
    expect(snapX(5, 2)).toBe(4);
    expect(snapX(3, 2)).toBe(3); // a third after a half
    expect(snapX(2, 3)).toBe(2); // a half after a third
    expect(snapX(1, 3)).toBe(2);
    expect(snapX(4, 3)).toBe(3);
    expect(snapX(3, 4)).toBe(2);
    expect(snapX(4, 6)).toBe(0);
  });

  it('steps through the widths and starts', () => {
    expect([2, 3, 4, 6].map(w => stepWidth(w, 1))).toEqual([3, 4, 6, 6]);
    expect([2, 3, 4, 6].map(w => stepWidth(w, -1))).toEqual([2, 2, 3, 4]);
    expect([0, 2, 3, 4].map(x => stepX(x, 2, 1))).toEqual([2, 3, 4, 4]);
    expect([0, 2, 3].map(x => stepX(x, 3, 1))).toEqual([2, 3, 3]);
    expect([stepX(0, 4, 1), stepX(2, 4, 1), stepX(2, 4, -1)]).toEqual([2, 2, 0]);
    expect(stepX(3, 3, -1)).toBe(2);
    expect(stepX(0, 6, 1)).toBe(0);
  });
});

describe('showing and hiding', () => {
  it('closes the hole a hidden panel leaves and puts a shown one at the bottom', () => {
    const layout = compact([panel('a', 0, 0, 6, 1), panel('b', 0, 1, 6, 1), panel('c', 0, 2, 6, 1)]);
    const hidden = hidePanel(layout, 'a');
    expect(at(visibleLayout(hidden), 'b')[1]).toBe(0);
    const shown = showPanel(visibleLayout(hidden).concat(hidden.filter(p => p.hidden)), 'a');
    expect(at(shown, 'a')[1]).toBe(2);
  });

  it('leaves out panels with nothing to show', () => {
    const layout = visibleLayout(compact([panel('a', 0, 0, 6, 1), panel('b', 0, 1, 6, 1)]), new Set(['a']));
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

  it('keeps saved places, snaps odd values, drops unknown and repeated panels and appends new ones', () => {
    const saved: DashboardPanelLayout[] = [
      { id: 'users', x: 0, y: 0, w: 6, h: 3, hidden: false },
      { id: 'weather', x: 0, y: 0, w: 2, h: 1, hidden: false },
      { id: 'users', x: 2, y: 1, w: 2, h: 1, hidden: false },
      { id: 'library', x: 4, y: 0, w: 4, h: 7, hidden: true },
    ];
    const layout = normalizeLayout(saved, 6);
    expect(at(layout, 'users')).toEqual([0, 0, 6, 3]);
    expect(at(layout, 'library')).toEqual([2, 0, 4, 3]);
    expect(layout.find(p => p.id === 'library')!.hidden).toBe(true);
    expect(layout.some(p => p.id === 'weather')).toBe(false);
    expect(layout).toHaveLength(PANELS.length);
    expect(noOverlaps(layout)).toBe(true);
    // Panels missing from the layout come below it.
    expect(Math.min(...layout.filter(p => p.id !== 'users' && !p.hidden).map(p => p.y))).toBe(3);
  });

  it('scales layouts saved on the three-column grid', () => {
    const layout = normalizeLayout([
      { id: 'library', x: 1, y: 0, w: 2, h: 3, hidden: false },
      { id: 'users', x: 0, y: 0, w: 1, h: 1, hidden: false },
      { id: 'overview', x: 0, y: 3, w: 3, h: 1, hidden: false },
    ]);
    expect(at(layout, 'library')).toEqual([2, 0, 4, 3]);
    expect(at(layout, 'users')).toEqual([0, 0, 2, 1]);
    expect(at(layout, 'overview')).toEqual([0, 3, 6, 1]);
  });

  it('lays out layouts saved with widths only in their order', () => {
    const layout = normalizeLayout([
      { id: 'downloads', size: 'Medium', hidden: false },
      { id: 'activity', size: 'Small', hidden: false },
      { id: 'overview', size: 'Large', hidden: false },
    ]);
    expect(at(layout, 'downloads').slice(0, 3)).toEqual([0, 0, 4]);
    expect(at(layout, 'activity').slice(0, 3)).toEqual([4, 0, 2]);
    expect(at(layout, 'overview')[2]).toBe(6);
    expect(noOverlaps(layout)).toBe(true);
  });
});

describe('widthFor', () => {
  // Units of 140px with 20px gaps: a third (2 units) is 300px, a half 460px, two thirds 620px, full 940px.
  const width = (size: number) => widthFor(size, 140, 20);

  it('snaps to the nearest allowed width', () => {
    expect(width(300)).toBe(2);
    expect(width(370)).toBe(2);
    expect(width(390)).toBe(3);
    expect(width(530)).toBe(3);
    expect(width(550)).toBe(4);
    expect(width(770)).toBe(4);
    expect(width(800)).toBe(6);
  });

  it('stays between a third and full width', () => {
    expect(width(-200)).toBe(2);
    expect(width(5000)).toBe(6);
    expect(widthFor(300, 0, 0)).toBe(2);
  });
});

describe('cellsFor', () => {
  // Rows of 160px with 24px gaps.
  it('snaps heights to whole rows', () => {
    expect([100, 160, 251, 253, 500, 5000].map(h => cellsFor(h, 160, 24, 3))).toEqual([1, 1, 1, 2, 3, 3]);
  });
});

it('describes a size', () => {
  expect(sizeLabel({ w: 4, h: 3 })).toBe('Two thirds, tall');
  expect(sizeLabel({ w: 3, h: 1 })).toBe('Half, short');
  expect(sizeLabel({ w: 2, h: 2 })).toBe('One third, medium');
  expect(sizeLabel({ w: 6, h: 2 })).toBe('Full width, medium');
});
