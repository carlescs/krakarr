import { Dialogs } from '../../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Events } from '../../../core/events';
import { TranscodeJob } from '../../../core/models';
import { SEARCH_DEBOUNCE_MS } from '../../../core/paged-list';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { TranscodeJobs } from './transcode-jobs';

const job = (id: number, extra: Partial<TranscodeJob> = {}): TranscodeJob => ({
  id, title: `Movie ${id}`, movieId: id, seriesId: null, fileName: `Movie ${id}.mkv`, status: 'Queued', trigger: 'Scan', ruleName: 'H.264 → HEVC',
  queued: '2026-12-01T10:00:00Z', started: null, finished: null, sourceCodec: 'AVC', targetCodec: 'HEVC', encoder: null, hardware: false,
  sourceSize: 4_000_000_000, outputSize: null, encodeSeconds: null, message: null, progress: null, ...extra,
});

function create(status: 'active' | 'history', items: TranscodeJob[], total = items.length, allIds = items.map(j => j.id)) {
  const api = setupTest({
    api: mockApi({
      transcodeJobs: async ({ page }: { page: number }) => ({ items: page === 1 ? items : [], page, pageSize: 50, total }),
      transcodeJobIds: async () => allIds,
      deleteTranscodeJob: async () => undefined,
      retryTranscodeJob: async () => undefined,
      moveTranscodeJob: async () => undefined,
      clearFailedTranscodeJobs: async () => ({ removed: 2 }),
      deleteTranscodeJobs: async (ids: number[]) => ({ cancelled: ids.length, stopped: 0, removed: 0 }),
    }),
    providers: [{ provide: SEARCH_DEBOUNCE_MS, useValue: 0 }],
  });
  const fixture = TestBed.createComponent(TranscodeJobs);
  fixture.componentRef.setInput('status', status);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('TranscodeJobs', () => {
  afterEach(() => { vi.restoreAllMocks(); localStorage.clear(); });

  it('lists the queue with live progress and cancels jobs', async () => {
    const { api, fixture, el } = create('active', [
      job(1, {
        status: 'Running', encoder: 'hevc_vaapi', hardware: true,
        progress: { jobId: 1, stage: 'Encoding to HEVC with hevc_vaapi', percent: 42, remainingSeconds: 754 },
      }),
      job(2),
    ]);
    await settle(fixture);
    expect(api.transcodeJobs).toHaveBeenCalledWith({ status: 'active', page: 1, pageSize: 50 });
    expect(text(el)).toContain('Movie 1');
    expect(text(el)).toContain('hevc_vaapi');
    expect(text(el)).toContain('HW');
    expect(el.querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBe('42');
    expect(text(el)).toContain('Encoding to HEVC with hevc_vaapi');
    expect(text(el)).toContain('42 %');
    expect(text(el)).toContain('12m 34s left');

    // Live updates move the bar without refetching; ones for jobs not running here are ignored.
    const events = TestBed.inject(Events);
    events.transcodeProgress.next({ jobId: 1, stage: 'Encoding to HEVC with hevc_vaapi', percent: 57, remainingSeconds: 60 });
    events.transcodeProgress.next({ jobId: 2, stage: 'Encoding', percent: 10, remainingSeconds: null });
    await settle(fixture);
    expect(el.querySelectorAll('[role="progressbar"]').length).toBe(1);
    expect(el.querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBe('57');
    expect(text(el)).toContain('1m 0s left');
    events.transcodeProgress.next({ jobId: 1, stage: 'Checking the result', percent: null, remainingSeconds: null });
    await settle(fixture);
    expect(el.querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBeNull();
    expect(text(el)).toContain('Checking the result');
    expect(api.transcodeJobs).toHaveBeenCalledTimes(1);
    // A job's title opens its page.
    expect(el.querySelector('a[href="/transcoding/jobs/2"]')?.textContent?.trim()).toBe('Movie 2');
    expect(el.querySelector('a[href="/movies/2"]')).toBeNull();

    button(el, 'Cancel').click();
    await settle(fixture);
    expect(api.deleteTranscodeJob).toHaveBeenCalledWith(2);

    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Stop').click();
    await settle(fixture);
    expect(api.deleteTranscodeJob).toHaveBeenCalledWith(1);
  });

  it('shows the history with savings, retries, removes and clears failed jobs', async () => {
    const { api, fixture, el } = create('history', [
      job(3, { status: 'Succeeded', outputSize: 1_000_000_000, encodeSeconds: 600, finished: '2026-12-02T10:00:00Z' }),
      job(4, { status: 'Failed', message: 'ffmpeg failed' }),
      job(5, { status: 'Skipped', outputSize: 3_900_000_000, message: 'Not worth it' }),
    ], 120);
    await settle(fixture);
    expect(text(el)).toContain('−75 %');
    expect(text(el)).toContain('ffmpeg failed');
    expect(text(el)).toContain('Not worth it');
    expect(text(el, 'h2')).toContain('120');
    // A finished encode can't be retried.
    expect(el.querySelectorAll('button[title="Queue it again"]').length).toBe(1);

    button(el, 'Retry').click();
    await settle(fixture);
    expect(api.retryTranscodeJob).toHaveBeenCalledWith(4);

    button(el, 'Remove').click();
    await settle(fixture);
    expect(api.deleteTranscodeJob).toHaveBeenCalledWith(3);

    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Clear failed').click();
    await settle(fixture);
    expect(api.clearFailedTranscodeJobs).toHaveBeenCalled();
  });

  it('sorts, searches and filters the history on the server, and links each job to its page', async () => {
    const { api, fixture, el } = create('history', [job(4, { status: 'Succeeded', outputSize: 1_000_000_000 })]);
    await settle(fixture);
    expect(api.transcodeJobs).toHaveBeenLastCalledWith({ status: 'history', page: 1, pageSize: 50 });
    expect(el.querySelector('a[data-details="4"]')?.getAttribute('href')).toBe('/transcoding/jobs/4');

    type(el, '[data-outcome]', 'Failed');
    type(el, '[data-trigger]', 'Manual');
    type(el, '[data-sort]', 'saved');
    type(el, '[data-search]', ' dune ');
    await settle(fixture);
    expect(api.transcodeJobs).toHaveBeenLastCalledWith({
      status: 'history', page: 1, pageSize: 50, outcome: 'Failed', trigger: 'Manual', sort: 'saved', desc: true, q: 'dune',
    });
    (el.querySelector('[data-direction]') as HTMLButtonElement).click();
    await settle(fixture);
    expect(api.transcodeJobs).toHaveBeenLastCalledWith(expect.objectContaining({ sort: 'saved', desc: false }));

    // Nothing matches: the empty state offers every job again.
    api.transcodeJobs.mockResolvedValue({ items: [], page: 1, pageSize: 50, total: 0 });
    type(el, '[data-search]', 'nothing');
    await settle(fixture);
    expect(text(el, '[data-empty]')).toContain('No job matches');
    button(el, 'Show every job').click();
    await settle(fixture);
    expect(api.transcodeJobs).toHaveBeenLastCalledWith({ status: 'history', page: 1, pageSize: 50 });
  });

  it('saves and restores the history sort order in localStorage', async () => {
    const first = create('history', [job(4, { status: 'Succeeded' })]);
    await settle(first.fixture);

    type(first.el, '[data-sort]', 'saved');
    await settle(first.fixture);
    expect(JSON.parse(localStorage.getItem('krakarr.transcoding.historySort')!)).toEqual({ key: 'saved', desc: true });

    (first.el.querySelector('[data-direction]') as HTMLButtonElement).click();
    await settle(first.fixture);
    expect(JSON.parse(localStorage.getItem('krakarr.transcoding.historySort')!)).toEqual({ key: 'saved', desc: false });
    first.fixture.destroy();
    TestBed.resetTestingModule();

    // Reopening the history uses the saved sort and direction.
    const second = create('history', [job(4, { status: 'Succeeded' })]);
    await settle(second.fixture);
    expect(second.api.transcodeJobs).toHaveBeenLastCalledWith({
      status: 'history', page: 1, pageSize: 50, sort: 'saved', desc: false,
    });
    expect(second.el.querySelector<HTMLSelectElement>('[data-sort]')!.value).toBe('saved');
    second.fixture.destroy();
    TestBed.resetTestingModule();

    // Focusing a job resets the view to default without wiping the saved sort.
    Element.prototype.scrollIntoView ??= () => undefined;
    vi.spyOn(Element.prototype, 'scrollIntoView').mockImplementation(() => undefined);
    vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
    const focused = create('history', [job(4, { status: 'Succeeded' })]);
    focused.fixture.componentRef.setInput('focus', { id: 4, index: 0 });
    await settle(focused.fixture);
    expect(focused.api.transcodeJobs).toHaveBeenLastCalledWith({ status: 'history', page: 1, pageSize: 50 });
    expect(JSON.parse(localStorage.getItem('krakarr.transcoding.historySort')!)).toEqual({ key: 'saved', desc: false });
    focused.fixture.destroy();
    TestBed.resetTestingModule();

    // Title detail pages don't inherit the global history sort.
    const titlePage = create('history', [job(4, { status: 'Succeeded' })]);
    titlePage.fixture.componentRef.setInput('movieId', 4);
    await settle(titlePage.fixture);
    expect(titlePage.api.transcodeJobs).toHaveBeenLastCalledWith({ status: 'history', movieId: 4, page: 1, pageSize: 50 });
    titlePage.fixture.destroy();
    TestBed.resetTestingModule();

    // Malformed or unknown stored values fall back to the default.
    localStorage.setItem('krakarr.transcoding.historySort', '{bad json');
    const fallback = create('history', [job(4, { status: 'Succeeded' })]);
    await settle(fallback.fixture);
    expect(fallback.api.transcodeJobs).toHaveBeenLastCalledWith({ status: 'history', page: 1, pageSize: 50 });
  });

  it('has no filters on the queue', async () => {
    const { fixture, el } = create('active', [job(1)]);
    await settle(fixture);
    expect(el.querySelector('[data-history-filters]')).toBeNull();
  });

  it('scrolls through a long list without loading pages far below', async () => {
    const items = Array.from({ length: 50 }, (_, i) => job(i + 1, { status: 'Failed' }));
    const { api, fixture, el } = create('history', items, 5000);
    await settle(fixture);
    // Only the rows near the top are rendered, and only the first page is fetched.
    const rendered = el.querySelectorAll('li').length;
    expect(rendered).toBeGreaterThan(0);
    expect(rendered).toBeLessThan(50);
    expect(api.transcodeJobs).toHaveBeenCalledTimes(1);
  });

  it('scrolls to the focused job and highlights it', async () => {
    const scrolled: Element[] = [];
    Element.prototype.scrollIntoView ??= () => undefined;
    vi.spyOn(Element.prototype, 'scrollIntoView').mockImplementation(function (this: Element) { scrolled.push(this); });
    vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
    const { fixture, el } = create('history', [job(1, { status: 'Failed' }), job(2, { status: 'Succeeded' }), job(3, { status: 'Succeeded' })]);
    fixture.componentRef.setInput('focus', { id: 2, index: 1 });
    await settle(fixture);
    const focused = el.querySelectorAll('[data-focused]');
    expect(focused.length).toBe(1);
    expect(text(focused[0] as HTMLElement)).toContain('Movie 2');
    // Once the virtual scroll has rendered the row.
    await vi.waitFor(() => expect(scrolled.map(e => e.getAttribute('data-row'))).toEqual(['1']));
  });

  it('scrolls to where a focused job not loaded yet would be, so its page loads', async () => {
    const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
    const items = Array.from({ length: 50 }, (_, i) => job(i + 1, { status: 'Failed' }));
    const { fixture } = create('history', items, 5000);
    fixture.componentRef.setInput('focus', { id: 999, index: 1000 });
    await settle(fixture);
    await vi.waitFor(() => expect(scrollTo).toHaveBeenCalled());
    const top = (scrollTo.mock.calls[0][0] as ScrollToOptions).top!;
    expect(top).toBeGreaterThan(1000 * 80 - window.innerHeight);
  });

  it('selects every job of the list, loaded or not, and removes them together', async () => {
    const items = Array.from({ length: 50 }, (_, i) => job(i + 1, { status: 'Failed' }));
    const allIds = Array.from({ length: 120 }, (_, i) => i + 1);
    const { api, fixture, el } = create('history', items, 120, allIds);
    await settle(fixture);
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    el.querySelector<HTMLInputElement>('[data-select-all]')!.click();
    await settle(fixture);
    expect(api.transcodeJobIds).toHaveBeenCalledWith({ status: 'history' });
    expect(text(el)).toContain('120 selected');
    expect(el.querySelector<HTMLInputElement>('[data-select-all]')!.checked).toBe(true);
    button(el, 'Remove selected').click();
    await settle(fixture);
    expect(api.deleteTranscodeJobs).toHaveBeenCalledWith(allIds);
  });

  it('keeps the toolbar under the top bar and leaves room for it (and the tab bar) when a row comes into view', async () => {
    const { fixture, el } = create('active', [job(1), job(2)]);
    await settle(fixture);
    const toolbar = el.querySelector<HTMLElement>('[data-select-all]')!.parentElement!;
    expect(toolbar.classList).toContain('sticky');
    expect(toolbar.querySelector('h2')).not.toBeNull();
    // The toolbar's height is published for the rows' scroll margins (0 here: jsdom lays nothing out).
    expect(el.style.getPropertyValue('--kr-toolbar-height')).toBe('0px');
    const row = el.querySelector('li')!;
    expect(row.className).toContain('var(--kr-toolbar-height');
    expect(row.className).toContain('max-lg:scroll-mb-');
  });

  it('says when the queue is empty', async () => {
    const { fixture, el } = create('active', []);
    await settle(fixture);
    expect(text(el)).toContain('Nothing is waiting to be re-encoded.');
  });

  /** A pointer event at a height of the window (`PointerEvent` where the test DOM has it). */
  function pointer(target: EventTarget, type: string, clientY: number) {
    const init = { bubbles: true, cancelable: true, clientX: 40, clientY, button: 0 };
    const event = typeof PointerEvent === 'function' ? new PointerEvent(type, { ...init, pointerId: 1 }) : new MouseEvent(type, init);
    if (!('pointerId' in event)) Object.defineProperty(event, 'pointerId', { value: 1 });
    target.dispatchEvent(event);
  }

  it('reorders waiting jobs by dragging or with the arrow keys, keeping running ones on top', async () => {
    const { api, fixture, el } = create('active', [job(1, { status: 'Running' }), job(2), job(3), job(4)]);
    await settle(fixture);
    const titles = () => [...el.querySelectorAll('li a[data-details]')].map(a => a.textContent?.trim());
    const handle = (id: number) => el.querySelector<HTMLButtonElement>(`[data-move-handle="${id}"]`);
    expect(handle(1)).toBeNull();
    expect(handle(2)).not.toBeNull();

    // Rows are laid out from the known heights (jsdom lays nothing out, so the list starts at 0): the running job is
    // 114px high, waiting ones 80px. A press without moving is no drag; Escape cancels one.
    pointer(handle(4)!, 'pointerdown', 300);
    pointer(document, 'pointerup', 300);
    pointer(handle(4)!, 'pointerdown', 300);
    pointer(document, 'pointermove', 120);
    await settle(fixture);
    // The rows between its old and new place slide down to open a gap there, shown as a placeholder.
    const rows = () => [...el.querySelectorAll<HTMLElement>('li')].map(li => li.style.transform);
    expect(rows()).toEqual(['', 'translateY(80px)', 'translateY(80px)', '']);
    expect(el.querySelector<HTMLElement>('[data-drag-placeholder]')!.style.transform).toBe('translateY(114px)');
    // The row itself follows the pointer as a raised card, without the hooks of the real one.
    const preview = document.querySelector<HTMLElement>('body > .kr-drag-preview');
    expect(preview?.textContent).toContain('Movie 4');
    expect(preview?.querySelector('[data-move-handle]')).toBeNull();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await settle(fixture);
    expect(el.querySelector('[data-drag-placeholder]')).toBeNull();
    expect(rows()).toEqual(['', '', '', '']);
    expect(document.querySelector('.kr-drag-preview')).toBeNull();
    pointer(document, 'pointerup', 120);
    expect(api.moveTranscodeJob).not.toHaveBeenCalled();

    // Dragged above the running job: it lands at the top of the waiting jobs, before the one that was first.
    pointer(handle(4)!, 'pointerdown', 300);
    pointer(document, 'pointermove', 120);
    pointer(document, 'pointermove', 10);
    await settle(fixture);
    expect(el.querySelector<HTMLElement>('[data-drag-placeholder]')!.style.transform).toBe('translateY(114px)');
    pointer(document, 'pointerup', 10);
    await settle(fixture);
    expect(api.moveTranscodeJob).toHaveBeenLastCalledWith(4, { beforeId: 2 });
    expect(titles()).toEqual(['Movie 1', 'Movie 4', 'Movie 2', 'Movie 3']);

    // Down with the keyboard: after its new neighbour. It can't go above the running job.
    handle(4)!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown' }));
    await settle(fixture);
    expect(api.moveTranscodeJob).toHaveBeenLastCalledWith(4, { afterId: 2 });
    expect(titles()).toEqual(['Movie 1', 'Movie 2', 'Movie 4', 'Movie 3']);
    handle(2)!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp' }));
    await settle(fixture);
    expect(api.moveTranscodeJob).toHaveBeenCalledTimes(2);
  });

  it('scrolls the window while dragging near its bottom, above the phone tab bar', async () => {
    const { fixture, el } = create('active', [job(1, { status: 'Running' }), job(2), job(3), job(4)]);
    await settle(fixture);
    const scroll = vi.spyOn(window, 'scrollBy').mockImplementation(() => undefined);
    const bottom = window.innerHeight;
    const drag = async (y: number) => {
      scroll.mockClear();
      pointer(el.querySelector('[data-move-handle="2"]')!, 'pointerdown', 150);
      pointer(document, 'pointermove', y);
      await new Promise(resolve => setTimeout(resolve, 50)); // a few animation frames
      pointer(document, 'pointerup', y);
      await settle(fixture);
    };

    // Without a tab bar (wide screens) the edge is the window's bottom.
    await drag(bottom - 100);
    expect(scroll).not.toHaveBeenCalled();
    await drag(bottom - 10);
    expect(scroll).toHaveBeenCalledWith(0, expect.any(Number));
    expect(scroll.mock.calls[0][1] as number).toBeGreaterThan(0);

    // With the tab bar showing, the edge is its top: a pointer just above it scrolls.
    const bar = document.createElement('nav');
    bar.setAttribute('data-bottom-bar', '');
    bar.getBoundingClientRect = () => ({ top: bottom - 64, bottom, height: 64 }) as DOMRect;
    document.body.appendChild(bar);
    try {
      await drag(bottom - 100);
      expect(scroll.mock.calls[0]?.[1] as number).toBeGreaterThan(0);
    } finally {
      bar.remove();
    }
  });

  it('does not reorder the history', async () => {
    const { fixture, el } = create('history', [job(3, { status: 'Failed' }), job(4, { status: 'Failed' })]);
    await settle(fixture);
    expect(el.querySelector('[data-move-handle]')).toBeNull();
  });

  it('cancels the selected jobs together, asking first when one is running', async () => {
    const { api, fixture, el } = create('active', [job(1, { status: 'Running' }), job(2), job(3), job(4)]);
    await settle(fixture);
    const box = (id: number) => el.querySelector<HTMLInputElement>(`[data-select="${id}"]`)!;
    expect(el.querySelector('[role="toolbar"]')).toBeNull();

    // A single waiting job: no question. Shift+click selects the range.
    box(2).click();
    await settle(fixture);
    expect(text(el)).toContain('1 selected');
    button(el, 'Cancel selected').click();
    await settle(fixture);
    expect(api.deleteTranscodeJobs).toHaveBeenLastCalledWith([2]);
    expect(el.querySelector('[role="toolbar"]')).toBeNull();

    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(false);
    box(1).click();
    box(3).dispatchEvent(new MouseEvent('click', { shiftKey: true }));
    await settle(fixture);
    expect(text(el)).toContain('3 selected');
    button(el, 'Cancel selected').click();
    await settle(fixture);
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('The running one stops'), expect.anything());
    expect(api.deleteTranscodeJobs).toHaveBeenCalledTimes(1);

    confirm.mockResolvedValue(true);
    button(el, 'Cancel selected').click();
    await settle(fixture);
    expect(api.deleteTranscodeJobs).toHaveBeenLastCalledWith([1, 2, 3]);
  });

  it('removes every selected job from the history', async () => {
    const { api, fixture, el } = create('history', [job(3, { status: 'Failed' }), job(4, { status: 'Cancelled' })]);
    await settle(fixture);
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    el.querySelector<HTMLInputElement>('[data-select-all]')!.click();
    await settle(fixture);
    expect(text(el)).toContain('2 selected');
    button(el, 'Remove selected').click();
    await settle(fixture);
    expect(api.deleteTranscodeJobs).toHaveBeenCalledWith([3, 4]);
  });
});
