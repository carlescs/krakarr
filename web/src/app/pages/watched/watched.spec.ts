import { Dialogs } from '../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { UserRole, WatchedMovie, WatchedMoviePage } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { WatchedPage } from './watched';

const movie = (m: Partial<WatchedMovie>): WatchedMovie => ({
  id: 1, movieId: 10, title: 'Arrival', year: 2016, status: 'Pending', requestedById: 2, requestedBy: 'kim', watchedAt: '2026-01-01T20:00:00Z',
  remindAt: null, snoozed: false, ...m,
});

const page = (results: WatchedMovie[], extra: Partial<WatchedMoviePage> = {}): WatchedMoviePage =>
  ({ enabled: true, requireApproval: true, remindAfterDays: 7, results, total: results.length, ...extra });

async function render(role: UserRole, data: WatchedMoviePage, answer = vi.fn(async () => ({ outcome: 'Kept' }))) {
  const api = setupTest({ role, api: mockApi({ watchedMovies: async () => data, answerWatchedMovie: answer }) });
  const fixture = TestBed.createComponent(WatchedPage);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('WatchedPage', () => {
  afterEach(() => vi.restoreAllMocks());

  afterEach(() => vi.unstubAllGlobals());

  it('lets a user ask to delete, keep or be reminded', async () => {
    const answer = vi.fn(async () => ({ outcome: 'AwaitingApproval' }));
    const { api, fixture, el } = await render('User', page([movie({})]), answer);
    expect(text(el, 'h1')).toBe('Watched movies');
    expect(text(el)).not.toContain('Requested by kim');
    expect(button(el, 'Remind me in 7 days')).toBeTruthy();
    expect(button(el, 'Keep')).toBeTruthy();

    button(el, 'Ask to delete').click();
    await settle(fixture);
    // Only a request to staff: no confirmation.
    expect(api.answerWatchedMovie).toHaveBeenCalledWith(1, 'delete');
    expect(api.watchedMovies).toHaveBeenCalledTimes(2);
  });

  it('shows staff the deletions to approve and confirms before deleting', async () => {
    const awaiting = movie({ id: 2, status: 'AwaitingApproval', deletionRequestedBy: 'kim', deletionRequestedAt: '2026-01-02T10:00:00Z' });
    const { api, fixture, el } = await render('Admin', page([awaiting, movie({ id: 3, title: 'Heat', requestedBy: null, requestedById: null })]),
      vi.fn(async () => ({ outcome: 'Deleted' })));
    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    expect(text(el)).toContain('Deletion waiting for approval');
    expect(text(el)).toContain('Deletion asked by kim');
    expect(text(el)).toContain('Not requested');

    const row = el.querySelector('[data-watched="2"]') as HTMLElement;
    expect(() => button(row, 'Remind me')).toThrow();
    button(row, 'Approve deletion').click();
    await settle(fixture);
    expect(confirm).toHaveBeenCalled();
    expect(api.answerWatchedMovie).toHaveBeenCalledWith(2, 'delete');

    button(el.querySelector('[data-watched="3"]') as HTMLElement, 'Keep').click();
    await settle(fixture);
    expect(api.answerWatchedMovie).toHaveBeenCalledWith(3, 'keep');
  });

  it('marks snoozed movies and explains when the feature is off', async () => {
    const snoozed = await render('User', page([movie({ snoozed: true, remindAt: '2026-02-01T00:00:00Z' })]));
    expect(text(snoozed.el)).toContain('Reminder on');
    TestBed.resetTestingModule();

    const off = await render('Admin', page([], { enabled: false }));
    expect(text(off.el)).toContain('turned off');
    expect(text(off.el)).toContain('Settings → Media servers');
  });
});
