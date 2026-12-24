import { Dialogs } from '../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { MediaRequest, UserRole } from '../../core/models';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { RequestsPage } from './requests';

const request = (r: Partial<MediaRequest>): MediaRequest => ({
  id: 1, kind: 'Add', mediaType: 'Movie', tmdbId: 1, title: 'Arrival', year: 2016, status: 'Pending', requestedById: 2, requestedBy: 'kim', requestedAt: '2026-01-01T00:00:00Z', ...r,
});

async function render(role: UserRole, results: MediaRequest[], extra: Record<string, (...args: never[]) => unknown> = {}) {
  const api = setupTest({
    role,
    api: mockApi({
      requests: async () => ({ results, page: 1, totalPages: 1, total: results.length }),
      qualityProfiles: async () => [
        { id: 1, name: 'HD-1080p', allowedQualityIds: [1], cutoffQualityId: 1, upgradeAllowed: true, minSizeMb: 0, maxSizeMb: 0, formatScores: [], minFormatScore: 0, cutoffFormatScore: 0 },
        { id: 2, name: 'Ultra-HD', allowedQualityIds: [2], cutoffQualityId: 2, upgradeAllowed: true, minSizeMb: 0, maxSizeMb: 0, formatScores: [], minFormatScore: 0, cutoffFormatScore: 0 },
      ],
      ...extra,
    }),
  });
  const fixture = TestBed.createComponent(RequestsPage);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('RequestsPage', () => {
  afterEach(() => vi.restoreAllMocks());

  afterEach(() => vi.unstubAllGlobals());

  it('shows staff the pending queue with approve and decline', async () => {
    const { api, fixture, el } = await render('Manager', [request({})], { declineRequest: async () => undefined });
    expect(api.requests).toHaveBeenCalledWith('Pending', 1, {});
    expect(text(el, 'h1')).toBe('Requests');
    expect(text(el)).toContain('Requested by kim');

    button(el, 'Approve').click();
    await settle(fixture);
    expect(el.querySelector('kr-add-movie-modal')).not.toBeNull();

    button(el, 'Cancel').click();
    await settle(fixture);
    button(el, 'Decline').click();
    await settle(fixture);
    type(el, '#decline-reason', ' Not on any service ');
    await settle(fixture);
    button(el.querySelector('[role="dialog"]') as HTMLElement, 'Decline').click();
    await settle(fixture);
    expect(api.declineRequest).toHaveBeenCalledWith(1, 'Not on any service');
  });

  it('approves download requests with a confirmation dialog', async () => {
    const downloadReq = request({
      id: 10, kind: 'Download', mediaType: 'Series', libraryId: 4, title: 'Severance', year: 2022,
      seasonNumber: 1, episodeNumber: 2, episodeTitle: 'Half Loop',
    });
    const { api, fixture, el } = await render('Manager', [downloadReq], { approveRequest: async () => ({ ...downloadReq, status: 'Approved' }) });
    expect(text(el)).toContain('Download · S01E02');
    expect(text(el)).toContain('S01E02 · Half Loop');

    button(el, 'Approve').click();
    await settle(fixture);
    const dialog = el.querySelector('[role="dialog"]') as HTMLElement;
    expect(text(dialog)).toContain('Approve download');
    button(dialog, 'Approve').click();
    await settle(fixture);
    expect(api.approveRequest).toHaveBeenCalledWith(10, { searchNow: true });
  });

  it('approves quality requests with the requested quality profile pre-selected', async () => {
    const qualityReq = request({
      id: 11, kind: 'Quality', mediaType: 'Movie', libraryId: 8, title: 'Dune', year: 2021,
      qualityProfileId: 2, qualityProfileName: 'Ultra-HD',
    });
    const { api, fixture, el } = await render('Manager', [qualityReq], { approveRequest: async () => ({ ...qualityReq, status: 'Approved' }) });
    expect(text(el)).toContain('Quality · Ultra-HD');

    button(el, 'Approve').click();
    await settle(fixture);
    const dialog = el.querySelector('[role="dialog"]') as HTMLElement;
    expect(text(dialog)).toContain('Approve quality · Dune');
    button(dialog, 'Approve').click();
    await settle(fixture);
    expect(api.approveRequest).toHaveBeenCalledWith(11, { qualityProfileId: 2, searchNow: true });
  });

  it('sorts on the server', async () => {
    const { api, fixture, el } = await render('Admin', [request({})]);
    const select = el.querySelector<HTMLSelectElement>('select[aria-label="Sort requests"]')!;
    select.value = 'title';
    select.dispatchEvent(new Event('change'));
    await settle(fixture);
    expect(api.requests).toHaveBeenLastCalledWith('Pending', 1, { sort: 'title', desc: false });
  });

  it('loads the next page as the list scrolls, and reloads every loaded page after a change', async () => {
    const { api, fixture, el } = await render('Admin', [], {
      requests: async (_status: string, page: number) => ({
        results: page === 1 ? [request({ id: 1, title: 'Arrival' })] : [request({ id: 1, title: 'Arrival' }), request({ id: 2, title: 'Dune' })],
        page, totalPages: 2, total: 2,
      }),
      deleteRequest: async () => undefined,
    });
    // Without IntersectionObserver the end of the list counts as in view, so the second page follows.
    expect(api.requests).toHaveBeenCalledWith('Pending', 2, {});
    expect(text(el)).toContain('Dune');
    expect(el.querySelectorAll('li')).toHaveLength(2); // the overlap shows once
    expect(text(el)).not.toContain('Next');

    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    api.requests.mockClear();
    button(el, 'More actions for Arrival').click();
    await settle(fixture);
    button(el, 'Delete…').click();
    await settle(fixture);
    expect(api.requests).toHaveBeenCalledWith('Pending', 1, {});
    expect(api.requests).toHaveBeenCalledWith('Pending', 2, {});
  });

  it('switches filters', async () => {
    const { api, fixture, el } = await render('Admin', []);
    expect(text(el)).toContain('No pending requests.');
    button(el, 'All').click();
    await settle(fixture);
    expect(api.requests).toHaveBeenLastCalledWith(undefined, 1, {});
    expect(text(el)).toContain('No requests.');
    const router = TestBed.inject(Router);
    expect(router.url).toBe('/?status=all');
    await router.navigateByUrl('/?status=declined&sort=title');
    await settle(fixture);
    expect(api.requests).toHaveBeenLastCalledWith('Declined', 1, { sort: 'title', desc: false });
    expect(el.querySelector<HTMLSelectElement>('select')!.value).toBe('title');
  });

  it('marks the results of the user\'s requests as seen', async () => {
    const { api } = await render('User', [request({ status: 'Approved' })], { markRequestsSeen: async () => undefined });
    expect(api.markRequestsSeen).toHaveBeenCalled();
  });

  it('lets users withdraw their own pending requests', async () => {
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const { api, fixture, el } = await render('User', [request({ id: 5 })], { deleteRequest: async () => undefined });
    expect(api.requests).toHaveBeenCalledWith(undefined, 1, {});
    expect(text(el, 'h1')).toBe('My requests');
    expect(text(el, 'li')).not.toContain('Approve');
    button(el, 'Withdraw').click();
    await settle(fixture);
    expect(api.deleteRequest).toHaveBeenCalledWith(5);
  });

  it('points users with no requests to Discover', async () => {
    const { el } = await render('User', []);
    expect(text(el)).toContain("You haven't requested anything yet.");
    expect(el.querySelector('a[href="/discover"]')).not.toBeNull();
  });
});
