import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { DashboardRecent } from '../../../core/models';
import { settle, setupTest, text } from '../../../../testing/test-setup';
import { PAGE_SIZE, Recent, SWIPE_THRESHOLD } from './recent';

function item(id: number, overrides: Partial<DashboardRecent> = {}): DashboardRecent {
  return { mediaType: 'Movie', id, title: `Movie ${id}`, year: 2020, date: '2026-01-01T00:00:00Z', ...overrides };
}

const many = (count: number) => Array.from({ length: count }, (_, i) => item(i + 1));

async function render(imported: DashboardRecent[], added: DashboardRecent[] = [], played: DashboardRecent[] | null = null) {
  setupTest();
  const fixture = TestBed.createComponent(Recent);
  fixture.componentRef.setInput('imported', imported);
  fixture.componentRef.setInput('added', added);
  fixture.componentRef.setInput('played', played);
  await settle(fixture);
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

/** The page the track shows: the only one not hidden from assistive technology. */
const shown = (el: HTMLElement) => el.querySelector<HTMLElement>('[data-page][aria-hidden="false"]')?.dataset['page'];

function pointer(target: Element, type: string, x: number, y = 0) {
  const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0 });
  Object.defineProperty(event, 'pointerId', { value: 1 });
  Object.defineProperty(event, 'pointerType', { value: 'touch' });
  target.dispatchEvent(event);
}

async function swipe(fixture: { detectChanges(): void }, el: HTMLElement, dx: number, dy = 0) {
  const track = el.querySelector('[aria-roledescription="carousel"]')!;
  pointer(track, 'pointerdown', 200, 100);
  pointer(track, 'pointermove', 200 + dx / 2, 100 + dy / 2);
  pointer(track, 'pointermove', 200 + dx, 100 + dy);
  pointer(track, 'pointerup', 200 + dx, 100 + dy);
  await settle(fixture as never);
}

describe('Recent', () => {
  it('splits the list into pages with a dot for each', async () => {
    const { fixture, el } = await render(many(PAGE_SIZE * 2 + 2));

    expect(el.querySelectorAll('[data-page]')).toHaveLength(3);
    expect(el.querySelectorAll('[data-page="0"] li')).toHaveLength(PAGE_SIZE);
    expect(el.querySelectorAll('[data-page="2"] li')).toHaveLength(2);
    const dots = [...el.querySelectorAll('[data-pager] button')] as HTMLButtonElement[];
    expect(dots.map(d => d.getAttribute('aria-label'))).toEqual(['Page 1', 'Page 2', 'Page 3']);
    expect(shown(el)).toBe('0');
    expect(el.querySelector('[data-page="1"]')!.hasAttribute('inert')).toBe(true);

    const marker = el.querySelector<HTMLElement>('[data-pager-marker]')!;
    expect(marker.style.transform).toBe('translateX(0rem)');

    dots[2].click();
    await settle(fixture);
    // The same marker element moves, so the change of dot can animate.
    expect(el.querySelector('[data-pager-marker]')).toBe(marker);
    expect(marker.style.transform).toBe('translateX(3.5rem)');
    expect(shown(el)).toBe('2');
    expect(dots[2].getAttribute('aria-current')).toBe('true');
    expect(dots[0].hasAttribute('aria-current')).toBe(false);
  });

  it('turns the page with a horizontal swipe', async () => {
    const { fixture, el } = await render(many(PAGE_SIZE * 3));

    await swipe(fixture, el, -(SWIPE_THRESHOLD + 10));
    expect(shown(el)).toBe('1');
    await swipe(fixture, el, -(SWIPE_THRESHOLD + 10));
    await swipe(fixture, el, -(SWIPE_THRESHOLD + 10)); // already on the last page
    expect(shown(el)).toBe('2');
    await swipe(fixture, el, SWIPE_THRESHOLD + 10);
    expect(shown(el)).toBe('1');

    // Short drags snap back, and mostly vertical ones are left to the page's scrolling.
    await swipe(fixture, el, -(SWIPE_THRESHOLD - 10));
    expect(shown(el)).toBe('1');
    await swipe(fixture, el, -(SWIPE_THRESHOLD + 10), 200);
    expect(shown(el)).toBe('1');
  });

  it('does not open a poster at the end of a swipe', async () => {
    const { el } = await render(many(PAGE_SIZE * 2));
    const track = el.querySelector('[aria-roledescription="carousel"]')!;
    const link = el.querySelector('[data-page="0"] a')!;
    pointer(link, 'pointerdown', 200);
    pointer(link, 'pointermove', 150);
    pointer(link, 'pointerup', 140);

    // Browsers send the click right after the pointerup that ends the drag.
    const afterSwipe = new MouseEvent('click', { bubbles: true, cancelable: true });
    link.dispatchEvent(afterSwipe);
    expect(afterSwipe.defaultPrevented).toBe(true);

    // Only that one click: the next goes through.
    const next = new MouseEvent('click', { bubbles: true, cancelable: true });
    track.dispatchEvent(next);
    expect(next.defaultPrevented).toBe(false);
  });

  it('keeps the browser from dragging poster images, so a mouse drag swipes', async () => {
    const { el } = await render([item(1, { posterUrl: '/poster.jpg' })]);
    const drag = new Event('dragstart', { bubbles: true, cancelable: true });
    el.querySelector('[data-page="0"] img')!.dispatchEvent(drag);
    expect(drag.defaultPrevented).toBe(true);
  });

  it('reacts to the next tap after a swipe that ends without a click', async () => {
    const { fixture, el } = await render(many(PAGE_SIZE * 3));
    await swipe(fixture, el, -(SWIPE_THRESHOLD + 10));
    (el.querySelectorAll('[data-pager] button')[2] as HTMLButtonElement).click();
    await settle(fixture);
    expect(shown(el)).toBe('2');

    await swipe(fixture, el, SWIPE_THRESHOLD + 10);
    await new Promise(resolve => setTimeout(resolve));
    const tap = new MouseEvent('click', { bubbles: true, cancelable: true });
    el.querySelector('[aria-roledescription="carousel"]')!.dispatchEvent(tap);
    expect(tap.defaultPrevented).toBe(false);
  });

  it('switches tabs and starts the new list on its first page', async () => {
    const { fixture, el } = await render(many(PAGE_SIZE * 2), [item(8, { mediaType: 'Series', title: 'Andor' })]);
    (el.querySelectorAll('[data-pager] button')[1] as HTMLButtonElement).click();
    await settle(fixture);
    expect(shown(el)).toBe('1');

    ([...el.querySelectorAll('[role="tab"]')] as HTMLElement[]).find(t => t.textContent!.trim() === 'Added')!.click();
    await settle(fixture);
    expect(el.querySelector('[role="tab"][aria-selected="true"]')!.textContent).toContain('Added');
    expect(shown(el)).toBe('0');
    expect(el.querySelector('[data-list="recently-added"] a[href="/series/8"]')).not.toBeNull();
    expect(text(el, '[data-list="recently-added"]')).toContain('Series');
    // A single page needs no dots.
    expect(el.querySelector('[data-pager]')).toBeNull();
  });

  it('says when either list is empty', async () => {
    const { fixture, el } = await render([], []);
    expect(text(el)).toContain('Nothing imported yet.');
    ([...el.querySelectorAll('[role="tab"]')] as HTMLElement[]).find(t => t.textContent!.trim() === 'Added')!.click();
    await settle(fixture);
    expect(text(el)).toContain('Nothing in the library yet.');
  });

  it('shows a Played tab only when a media server reports play status', async () => {
    const tabs = (el: HTMLElement) => [...el.querySelectorAll('[role="tab"]')].map(t => t.textContent?.trim());
    expect(tabs((await render(many(1))).el)).toEqual(['Imported', 'Added']);

    TestBed.resetTestingModule();
    const { fixture, el } = await render(many(1), [], [
      item(5, { mediaType: 'Series', title: 'Andor', seasonNumber: 1, episodeNumber: 3, server: 'Jellyfin', finished: false }),
      item(6, { title: 'Alien', server: 'Plex', finished: true }),
    ]);
    expect(tabs(el)).toEqual(['Imported', 'Added', 'Played']);
    ([...el.querySelectorAll('[role="tab"]')] as HTMLElement[]).find(t => t.textContent!.trim() === 'Played')!.click();
    await settle(fixture);

    const links = [...el.querySelectorAll('[data-list="recently-played"] a')];
    expect(links.map(a => a.getAttribute('href'))).toEqual(['/series/5', '/movies/6']);
    expect(text(links[0] as HTMLElement)).toContain('S01E03 ·');
    expect(links[0].getAttribute('title')).toBe('Andor (2020) · S01E03 · part-way watched on Jellyfin');
    expect(links[1].getAttribute('title')).toBe('Alien (2020) · watched on Plex');

    // Back to Imported when the tab goes away.
    fixture.componentRef.setInput('played', null);
    await settle(fixture);
    expect(tabs(el)).toEqual(['Imported', 'Added']);
    expect(el.querySelector('[role="tab"][aria-selected="true"]')!.textContent).toContain('Imported');
  });

  it('says when nothing from the library was played', async () => {
    const { fixture, el } = await render([], [], []);
    ([...el.querySelectorAll('[role="tab"]')] as HTMLElement[]).find(t => t.textContent!.trim() === 'Played')!.click();
    await settle(fixture);
    expect(text(el, '[data-section="recent"]')).toContain('Nothing from the library played yet.');
  });
});
