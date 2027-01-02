import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { Api } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { Events } from '../../../core/events';
import { Toasts } from '../../../core/toast';
import { button, mockApi, settle, setupTest, testLibrary, text } from '../../../../testing/test-setup';
import { SeriesDetailPage, episodeCodes } from './series-detail';

describe('SeriesDetailPage', () => {
  it('reloads and resets per-title state when the id input changes', async () => {
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: `Series ${id}`, monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: id }] })),
      episodes: vi.fn(async (id: number) => [{ id: id * 100, seriesId: id, seasonNumber: id, episodeNumber: 1 }]),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: false, useEmbeddedSubtitles: true, languages: [] })),
      subtitleLanguages: vi.fn(async () => []),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    type Page = {
      series: () => { id: number } | null;
      episodes: () => { seriesId: number }[];
      expanded: () => Set<number>;
      confirmDelete: { set(v: boolean): void; (): boolean };
    };
    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as Page;
    fixture.componentRef.setInput('id', 1);
    await fixture.whenStable();
    expect(page.series()?.id).toBe(1);
    expect([...page.expanded()]).toEqual([1]);

    page.confirmDelete.set(true);
    fixture.componentRef.setInput('id', 2);
    await fixture.whenStable();
    expect(api.series).toHaveBeenLastCalledWith(2);
    expect(page.series()?.id).toBe(2);
    expect(page.episodes().map(e => e.seriesId)).toEqual([2]);
    expect([...page.expanded()]).toEqual([2]);
    expect(page.confirmDelete()).toBe(false);
  });

  it('saves an edited title, trimmed', async () => {
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: 'Same Name', metadataTitle: 'Same Name', monitored: true, seasonFolder: true, qualityProfileId: 1, libraryId: 2, numbering: 'Library', seasons: [] })),
      episodes: vi.fn(async () => []),
      qualityProfiles: vi.fn(async () => []),
      libraries: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: false, useEmbeddedSubtitles: true, languages: [] })),
      subtitleLanguages: vi.fn(async () => []),
      updateSeries: vi.fn(async () => undefined),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as { editTitle: string; editLibraryId: number; editNumbering: string; saveEdit(): Promise<void>; toggleSeries(): Promise<void> };
    fixture.componentRef.setInput('id', 3);
    await fixture.whenStable();
    expect(page.editTitle).toBe('Same Name');

    page.editTitle = '  Same Name (US) ';
    await page.saveEdit();
    expect(api.updateSeries).toHaveBeenLastCalledWith(3, true, 1, true, null, 'Same Name (US)', 2, 'Library', false);

    // Moving it to another library.
    page.editLibraryId = 5;
    await page.saveEdit();
    expect(api.updateSeries).toHaveBeenLastCalledWith(3, true, 1, true, null, 'Same Name', 5, 'Library', false);

    // Numbering of its own, overriding the library's.
    page.editNumbering = 'Absolute';
    await page.saveEdit();
    expect(api.updateSeries).toHaveBeenLastCalledWith(3, true, 1, true, null, 'Same Name', 2, 'Absolute', false);

    // Toggling monitoring leaves the title alone.
    await page.toggleSeries();
    expect(api.updateSeries).toHaveBeenLastCalledWith(3, false, 1, true, null);
  });

  it('marks downloaded episodes missing a wanted subtitle language, per season', async () => {
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1 }] })),
      episodes: vi.fn(async () => [
        { id: 1, seriesId: 3, seasonNumber: 1, episodeNumber: 1, episodeFile: { id: 10 } },
        { id: 2, seriesId: 3, seasonNumber: 1, episodeNumber: 2, episodeFile: { id: 11 } },
        { id: 3, seriesId: 3, seasonNumber: 1, episodeNumber: 3 },
      ]),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => [
        { id: 1, episodeFileId: 10, language: 'en', forced: false, provider: 'opensubtitles' },
        { id: 2, episodeFileId: 10, language: 'es', forced: false, provider: 'opensubtitles' },
        { id: 3, episodeFileId: 11, language: 'en', forced: false, provider: 'opensubtitles' },
      ]),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: true, useEmbeddedSubtitles: true, languages: ['en', 'es'] })),
      subtitleLanguages: vi.fn(async () => []),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as { missingSubtitles: () => Map<number, string[]>; seasonSubtitleGaps: () => Map<number, number> };
    fixture.componentRef.setInput('id', 3);
    await fixture.whenStable();
    await new Promise(resolve => setTimeout(resolve));
    expect([...page.missingSubtitles()]).toEqual([[11, ['es']]]);
    expect(page.seasonSubtitleGaps().get(1)).toBe(1);
  });

  it('reviews the best subtitle match for each episode file of a season missing a language, once per file', async () => {
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1 }, { seasonNumber: 2 }] })),
      episodes: vi.fn(async () => [
        { id: 4, seriesId: 3, seasonNumber: 1, episodeNumber: 4, title: 'Last', episodeFile: { id: 13 } },
        { id: 1, seriesId: 3, seasonNumber: 1, episodeNumber: 1, title: 'Pilot', episodeFile: { id: 10 } },
        { id: 2, seriesId: 3, seasonNumber: 1, episodeNumber: 2, episodeFile: { id: 11 } },
        { id: 3, seriesId: 3, seasonNumber: 1, episodeNumber: 3, episodeFile: { id: 11 } },
        { id: 5, seriesId: 3, seasonNumber: 1, episodeNumber: 5, episodeFile: { id: 14 } },
        { id: 6, seriesId: 3, seasonNumber: 2, episodeNumber: 1, episodeFile: { id: 20 } },
      ]),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => [{ id: 1, episodeFileId: 14, language: 'en', forced: false, provider: 'opensubtitles' }]),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: true, useEmbeddedSubtitles: true, languages: ['en'] })),
      subtitleLanguages: vi.fn(async () => []),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as { reviewSeasonSubtitles(season: number): void; bestMatch: () => unknown[] | null };
    fixture.componentRef.setInput('id', 3);
    await fixture.whenStable();
    await new Promise(resolve => setTimeout(resolve));

    page.reviewSeasonSubtitles(1);
    expect(page.bestMatch()).toEqual([
      { episodeFileId: 10, label: 'S01E01 · Pilot' },
      { episodeFileId: 11, label: 'S01E02' },
      { episodeFileId: 13, label: 'S01E04 · Last' },
    ]);
  });

  it('reads which episodes were watched, per server', async () => {
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1 }], episodeFileCount: 2 })),
      episodes: vi.fn(async () => []),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: false, useEmbeddedSubtitles: true, languages: [] })),
      subtitleLanguages: vi.fn(async () => []),
      seriesJellyfinLink: vi.fn(async () => null),
      seriesPlayStatus: vi.fn(async () => [
        { server: 'Jellyfin', watched: 1, total: 2, episodes: [{ episodeId: 1, played: true }, { episodeId: 2, played: false, progress: 0.5 }] },
        { server: 'Plex', watched: 1, total: 2, episodes: [{ episodeId: 1, played: true }] },
      ]),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as { episodePlay: () => Map<number, { server: string; played: boolean; progress?: number }[]> };
    fixture.componentRef.setInput('id', 3);
    await fixture.whenStable();
    await new Promise(resolve => setTimeout(resolve));
    expect(api.seriesPlayStatus).toHaveBeenCalledWith(3);
    expect(page.episodePlay().get(1)?.map(s => s.server)).toEqual(['Jellyfin', 'Plex']);
    expect(page.episodePlay().get(2)).toEqual([expect.objectContaining({ server: 'Jellyfin', played: false, progress: 0.5 })]);
  });

  it('deletes all files of a season once each, then reloads', async () => {
    const file = (id: number, relativePath: string) => ({ id, relativePath, size: 1, quality: 'HDTV-720p', dateAdded: '2024-01-01T00:00:00Z' });
    const api = {
      series: vi.fn(async (id: number) => ({ id, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1 }, { seasonNumber: 2 }] })),
      episodes: vi.fn(async () => [
        { id: 1, seasonNumber: 1, episodeNumber: 1, episodeFile: file(10, 'Season 01/S01E01-E02.mkv') },
        { id: 2, seasonNumber: 1, episodeNumber: 2, episodeFile: file(10, 'Season 01/S01E01-E02.mkv') },
        { id: 3, seasonNumber: 1, episodeNumber: 3 },
        { id: 4, seasonNumber: 2, episodeNumber: 1, episodeFile: file(20, 'Season 02/S02E01.mkv') },
      ]),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: false, useEmbeddedSubtitles: true, languages: [] })),
      subtitleLanguages: vi.fn(async () => []),
      deleteEpisodeFiles: vi.fn(async () => ({ affected: 1, errors: [] })),
    };
    const toasts = { error: vi.fn(), show: vi.fn(), success: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: toasts },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    type Page = {
      confirmDeleteSeasonFiles(season: number): void;
      fileDeletion: () => { fileIds: number[]; paths: string[] } | null;
      deleteEpisodeFiles(unmonitor: boolean): Promise<void>;
      filesDeleted(): Promise<void>;
    };
    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as Page;
    fixture.componentRef.setInput('id', 1);
    await fixture.whenStable();

    page.confirmDeleteSeasonFiles(1);
    expect(page.fileDeletion()).toMatchObject({ fileIds: [10], paths: ['Season 01/S01E01-E02.mkv'] });

    await page.deleteEpisodeFiles(true);
    expect(api.deleteEpisodeFiles).toHaveBeenCalledWith([10], true);
    expect(toasts.success).toHaveBeenCalledWith('File deleted');

    api.series.mockClear();
    await page.filesDeleted();
    expect(page.fileDeletion()).toBeNull();
    expect(api.series).toHaveBeenCalledWith(1);
  });

  it('queues one episode file for re-encoding from its row', async () => {
    const file = { id: 10, relativePath: 'Season 01/Show - S01E01.mkv', size: 5e9, quality: 'WEBDL-1080p', dateAdded: '2026-11-29T00:00:00Z' };
    const api = setupTest({ api: mockApi({
      series: async () => ({ id: 1, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1, monitored: true, episodeCount: 2, episodeFileCount: 1 }] }),
      episodes: async () => [
        { id: 1, seasonNumber: 1, episodeNumber: 1, title: 'One', monitored: true, hasAired: true, episodeFile: file },
        { id: 2, seasonNumber: 1, episodeNumber: 2, title: 'Two', monitored: true, hasAired: true },
      ],
      qualityProfiles: async () => [],
      history: async () => ({ items: [] }),
      subtitleFiles: async () => [],
      libraryRequests: async () => [],
      untrackedFiles: async () => [],
      queueTranscode: async () => ({ checked: 1, matched: 1, queued: 1, matches: [], reason: null }),
    }) });
    const toasts = TestBed.inject(Toasts);
    const show = vi.spyOn(toasts, 'show');
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 1);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;

    const buttons = root.querySelectorAll<HTMLButtonElement>('[data-reencode-episode]');
    expect(buttons).toHaveLength(1); // only the episode with a file
    buttons[0].click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ episodeFileId: 10 });
    expect(show).toHaveBeenCalledWith('S01E01 queued for re-encoding');
  });

  it('offers to force an episode no rule matches', async () => {
    const file = { id: 10, relativePath: 'Season 01/Show - S01E01.mkv', size: 5e9, quality: 'WEBDL-1080p', dateAdded: '2026-11-29T00:00:00Z' };
    const api = setupTest({ api: mockApi({
      series: async () => ({ id: 1, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1, monitored: true, episodeCount: 1, episodeFileCount: 1 }] }),
      episodes: async () => [{ id: 1, seasonNumber: 1, episodeNumber: 1, title: 'One', monitored: true, hasAired: true, episodeFile: file }],
      qualityProfiles: async () => [],
      history: async () => ({ items: [] }),
      subtitleFiles: async () => [],
      libraryRequests: async () => [],
      untrackedFiles: async () => [],
      queueTranscode: async () => ({ checked: 1, matched: 0, queued: 0, matches: [], reason: 'Rule: below 2160p', canForce: true }),
    }) });
    const toasts = TestBed.inject(Toasts);
    const show = vi.spyOn(toasts, 'show');
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 1);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;

    root.querySelector<HTMLButtonElement>('[data-reencode-episode]')!.click();
    await settle(fixture);
    const dialog = root.querySelector<HTMLElement>('kr-force-transcode')!;
    expect(dialog.textContent).toContain('No re-encoding rule matches S01E01');
    expect(show).not.toHaveBeenCalled();

    api.queueTranscode.mockResolvedValue({ checked: 1, matched: 1, queued: 1, matches: [], reason: null });
    dialog.querySelector<HTMLButtonElement>('[data-force]')!.click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenLastCalledWith({ episodeFileId: 10, force: true });
    expect(show).toHaveBeenCalledWith('S01E01 queued for re-encoding');
    expect(root.querySelector('kr-force-transcode')).toBeNull();
  });

  it('lists files on disk that no episode uses, flags the episode and deletes them', async () => {
    const tracked = { id: 10, relativePath: 'Season 01/Show - S01E08 [WEBDL-2160p].mkv', size: 5e9, quality: 'WEBDL-2160p', dateAdded: '2026-11-29T00:00:00Z' };
    const copy = { relativePath: 'Season 01/Show - S01E08.mkv', size: 3e9, modified: '2026-11-20T00:00:00Z', quality: 'Unknown', episodes: 'S01E08', episodeIds: [8], problem: null };
    const api = setupTest({ api: mockApi({
      series: async () => ({ id: 1, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1, seasons: [{ seasonNumber: 1, monitored: true, episodeCount: 1, episodeFileCount: 1 }] }),
      episodes: async () => [{ id: 8, seasonNumber: 1, episodeNumber: 8, title: 'Eight', monitored: true, hasAired: true, episodeFile: tracked }],
      qualityProfiles: async () => [],
      history: async () => ({ items: [] }),
      subtitleFiles: async () => [],
      libraryRequests: async () => [],
      untrackedFiles: async () => [copy],
      deleteUntrackedFile: async () => undefined,
      deleteUntrackedFiles: async () => ({ affected: 2, errors: [] }),
    }) });
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 1);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;

    expect(api.untrackedFiles).toHaveBeenCalledWith(1);
    expect(root.querySelector('[data-untracked-file]')?.textContent).toContain('Season 01/Show - S01E08.mkv');
    expect(root.querySelector('[data-episode-untracked]')?.textContent).toContain('+1 other file on disk');

    // The episode dialog lists the copy too, and its delete goes through the same confirmation.
    (root.querySelector('[data-episode-title]') as HTMLButtonElement).click();
    await settle(fixture);
    expect(root.querySelector('[data-other-file]')?.textContent).toContain('Season 01/Show - S01E08.mkv');
    (root.querySelector('[data-delete-other-file]') as HTMLButtonElement).click();
    await settle(fixture);
    expect(root.querySelector('[data-other-files]')).toBeNull(); // the episode dialog closed

    await settle(fixture);
    expect(root.querySelector('[data-unmonitor]')).toBeNull(); // nothing in the library to unmonitor
    api.untrackedFiles.mockImplementation(async () => []);
    [...root.querySelectorAll<HTMLButtonElement>('.btn-danger')].find(b => b.textContent?.includes('Delete'))!.click();
    await settle(fixture);
    expect(api.deleteUntrackedFile).toHaveBeenCalledWith(1, 'Season 01/Show - S01E08.mkv');
    expect(api.deleteUntrackedFiles).not.toHaveBeenCalled();
    expect(root.querySelector('[data-untracked-files]')).toBeNull();
    expect(root.querySelector('[data-episode-untracked]')).toBeNull();
  });

  it('lets plain users request episode and season downloads and quality changes', async () => {
    const ep1 = { id: 101, seriesId: 9, seasonNumber: 1, episodeNumber: 1, title: 'Pilot', monitored: false, hasAired: true };
    const ep2 = { id: 102, seriesId: 9, seasonNumber: 1, episodeNumber: 2, title: 'Second', monitored: false, hasAired: true };
    const ep3 = { id: 103, seriesId: 9, seasonNumber: 2, episodeNumber: 1, title: 'Next', monitored: true, hasAired: true, episodeFile: { id: 50 } };
    const ep4 = { id: 104, seriesId: 9, seasonNumber: 2, episodeNumber: 2, title: 'Soon', monitored: true, hasAired: false };
    const api = {
      series: vi.fn(async (id: number) => ({
        id, title: 'Show', monitored: true, seasonFolder: true, qualityProfileId: 1,
        seasons: [
          { seasonNumber: 1, monitored: false, episodeCount: 2, episodeFileCount: 0 },
          { seasonNumber: 2, monitored: true, episodeCount: 1, episodeFileCount: 1 },
        ],
      })),
      episodes: vi.fn(async () => [ep1, ep2, ep3, ep4]),
      qualityProfiles: vi.fn(async () => [{ id: 1, name: 'HD-1080p' }, { id: 2, name: 'Ultra-HD' }]),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      wantedSubtitleLanguages: vi.fn(async () => ({ enabled: false, useEmbeddedSubtitles: true, languages: [] })),
      subtitleLanguages: vi.fn(async () => []),
      libraryRequests: vi.fn(async () => []),
      requestDownload: vi.fn(async (_mediaType: string, _id: number, scope?: { seasonNumber?: number; episodeNumber?: number }) => ({
        id: scope?.episodeNumber ? 51 : 52, kind: 'Download', mediaType: 'Series', tmdbId: 100, libraryId: 9, title: 'Show',
        year: 2020, status: 'Pending', requestedById: 2, requestedAt: '2026-01-01T00:00:00Z',
        seasonNumber: scope?.seasonNumber, episodeNumber: scope?.episodeNumber,
      })),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => false } },
        { provide: Events, useValue: { downloads: signal([]), seriesUpdated: new Subject(), historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject() } },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(SeriesDetailPage, { set: { template: '', imports: [] } });

    type Page = {
      seasonHasMissing(s: { seasonNumber: number; episodeCount: number; episodeFileCount: number }): boolean;
      isEpisodeDownloadRequested(e: typeof ep1): boolean;
      requestEpisodeDownload(e: typeof ep1): Promise<void>;
      requestSeasonDownload(season: number): Promise<void>;
      pendingSeasonDownloads: () => Set<number>;
      pendingQuality: () => { qualityProfileName?: string } | null;
      onQualityRequested(req: unknown): void;
    };
    const fixture = TestBed.createComponent(SeriesDetailPage);
    const page = fixture.componentInstance as unknown as Page;
    fixture.componentRef.setInput('id', 9);
    await fixture.whenStable();

    expect(api.libraryRequests).toHaveBeenCalledWith('Series', 9);
    expect(page.seasonHasMissing({ seasonNumber: 1, episodeCount: 2, episodeFileCount: 0 })).toBe(true);
    // An unaired episode isn't missing: nothing to request yet.
    expect(page.seasonHasMissing({ seasonNumber: 2, episodeCount: 1, episodeFileCount: 1 })).toBe(false);

    await page.requestEpisodeDownload(ep1);
    expect(api.requestDownload).toHaveBeenLastCalledWith('Series', 9, { seasonNumber: 1, episodeNumber: 1 });
    expect(page.isEpisodeDownloadRequested(ep1)).toBe(true);
    expect(page.isEpisodeDownloadRequested(ep2)).toBe(false);

    // Requesting the whole season marks every episode in that season as requested.
    await page.requestSeasonDownload(1);
    expect(api.requestDownload).toHaveBeenLastCalledWith('Series', 9, { seasonNumber: 1 });
    expect(page.pendingSeasonDownloads().has(1)).toBe(true);
    expect(page.isEpisodeDownloadRequested(ep2)).toBe(true);

    page.onQualityRequested({ id: 53, kind: 'Quality', mediaType: 'Series', qualityProfileId: 2, qualityProfileName: 'Ultra-HD' });
    expect(page.pendingQuality()?.qualityProfileName).toBe('Ultra-HD');
  });

  it('collapses consecutive episodes into ranges, per season', () => {
    const e = (seasonNumber: number, episodeNumber: number) => ({ seasonNumber, episodeNumber });
    expect(episodeCodes([e(1, 2), e(1, 1), e(1, 3), e(1, 5), e(2, 1)])).toBe('S01E01–E03 E05, S02E01');
    expect(episodeCodes([e(3, 7)])).toBe('S03E07');
  });

  it('renders the real template for staff with seasons, episode files, history, edit and delete', async () => {
    const api = mockApi({
      series: async (id: number) => ({
        id, title: 'Breaking Bad', metadataTitle: 'Breaking Bad', year: 2008, status: 'Ended',
        network: 'AMC', monitored: true, seasonFolder: true, qualityProfileId: 1, libraryId: 2,
        numbering: 'Library', path: '/series/Breaking Bad', overview: 'A chemistry teacher...',
        tmdbId: 1396, imdbId: 'tt0903747',
        seasons: [
          { seasonNumber: 1, monitored: true, episodeCount: 2, episodeFileCount: 1 },
          { seasonNumber: 0, monitored: false, episodeCount: 1, episodeFileCount: 0 },
        ],
      }),
      episodes: async () => [
        {
          id: 101, seriesId: 1, seasonNumber: 1, episodeNumber: 1, title: 'Pilot',
          airDateUtc: '2008-01-20T00:00:00Z', monitored: true, hasFile: true,
          episodeFile: {
            id: 201, relativePath: 'Season 01/S01E01.mkv', size: 2_000_000_000,
            quality: 'Bluray-1080p', releaseGroup: 'NTb', dateAdded: '2026-01-01T00:00:00Z',
            mediaInfo: { videoCodec: 'x265', width: 1920, height: 1080, audio: [], warnings: [] },
          },
        },
        {
          id: 102, seriesId: 1, seasonNumber: 1, episodeNumber: 2, title: 'Cat\'s in the Bag...',
          airDateUtc: '2008-01-27T00:00:00Z', monitored: true, hasFile: false,
        },
      ],
      libraries: async () => [testLibrary(2, 'Series', 'Series'), testLibrary(4, 'Anime', 'Series')],
      qualityProfiles: async () => [{ id: 1, name: 'HD-1080p' }],
      history: async () => ({
        items: [{ id: 1, eventType: 'Imported', sourceTitle: 'S01E01.mkv', quality: 'Bluray-1080p', date: '2026-01-01T00:00:00Z' }],
      }),
      subtitleFiles: async () => [{ id: 1, episodeFileId: 201, language: 'en', forced: false, provider: 'opensubtitles' }],
      languages: async () => ({ all: [{ code: 'en', name: 'English' }], preferred: ['en'] }),
      wantedSubtitleLanguages: async () => ({ enabled: true, useEmbeddedSubtitles: true, languages: ['en'] }),
      subtitleLanguages: async () => ['en'],
      updateSeries: async () => undefined,
      deleteSeries: async () => undefined,
    });
    setupTest({ api });

    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 1);
    await settle(fixture);

    const root = fixture.nativeElement as HTMLElement;
    expect(root.textContent).toContain('Breaking Bad');
    expect(root.textContent).toContain('Season 1');
    expect(root.textContent).toContain('Specials');
    expect(root.textContent).toContain('Pilot');
    expect(root.textContent).toContain('S01E01.mkv');

    const page = fixture.componentInstance as unknown as {
      editing: { set(v: boolean): void };
      confirmDelete: { set(v: boolean): void };
      saveEdit(): Promise<void>;
      delete(): Promise<void>;
    };
    page.editing.set(true);
    await settle(fixture);
    expect(root.textContent).toContain('Edit Breaking Bad');
    await page.saveEdit();
    await settle(fixture);
    expect(api.updateSeries).toHaveBeenCalled();

    const navSpy = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    page.confirmDelete.set(true);
    await settle(fixture);
    expect(root.textContent).toContain('Delete Breaking Bad');
    await page.delete();
    expect(api.deleteSeries).toHaveBeenCalledWith(1, false);
    expect(navSpy).toHaveBeenCalled();
  });

  it('says when the page cannot load, and loads it on retry', async () => {
    const api = mockApi({ series: async () => { throw new HttpErrorResponse({ status: 404 }); } });
    setupTest({ api });
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el, 'h1')).toBe('Series not found');

    api.series.mockRejectedValue(new HttpErrorResponse({ status: 0 }));
    fixture.componentRef.setInput('id', 6);
    await settle(fixture);
    expect(text(el, 'h1')).toBe("Couldn't load this page");

    api.series.mockReturnValue(new Promise(() => { /* still loading */ }));
    button(el, 'Try again').click();
    await settle(fixture);
    expect(text(el)).toBe('Loading…');
    expect(api.series).toHaveBeenCalledTimes(3);
  });

  it('switches to daily numbering and offers to rename the files by air date', async () => {
    let numbering = 'Library';
    const api = mockApi({
      series: async (id: number) => ({ id, title: 'Show', metadataTitle: 'Show', monitored: true, path: '/tv/Show', qualityProfileId: 1, libraryId: 2, numbering,
        seasons: [{ seasonNumber: 1, monitored: true, episodeCount: 1, episodeFileCount: 1 }] }),
      episodes: async () => [{ id: 1, seasonNumber: 1, episodeNumber: 1, airDate: '2024-03-15', title: 'One', monitored: true, episodeFile: { id: 9, relativePath: 'a.mkv', size: 1, quality: 'WEBDL-1080p' } }],
      subtitleFiles: async () => [],
      history: async () => ({ items: [] }),
      updateSeries: vi.fn(async (...args: unknown[]) => { numbering = args[7] as string; }),
      seriesOrganizePreview: async () => ({ path: '/tv/Show', newPath: null, files: [{ existing: 'a.mkv', new: 'Show - 2024-03-15 - One.mkv' }] }),
    });
    setupTest({ api });
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;
    button(root, 'More').click();
    await settle(fixture);
    button(root, 'Edit…').click();
    await settle(fixture);
    const select = root.querySelector<HTMLSelectElement>('#edit_numbering')!;
    select.value = 'Daily';
    select.dispatchEvent(new Event('change'));
    button(root, 'Save').click();
    await settle(fixture);
    expect(api.updateSeries).toHaveBeenCalledWith(5, true, 1, undefined, null, 'Show', 2, 'Daily', false);
    expect(text(root, 'kr-organize-files')).toContain('→ Show - 2024-03-15 - One.mkv');
  });

  it('converts to continuous numbering and offers to rename the files', async () => {
    let continuousNumbering = false;
    const api = mockApi({
      series: async (id: number) => ({ id, title: 'Show', metadataTitle: 'Show', monitored: true, path: '/tv/Show', qualityProfileId: 1, libraryId: 2, numbering: 'Library', continuousNumbering,
        seasons: [{ seasonNumber: 2, monitored: true, episodeCount: 1, episodeFileCount: 1 }] }),
      episodes: async () => [{ id: 1, seasonNumber: 2, episodeNumber: 1, absoluteNumber: 14, title: 'One', monitored: true, episodeFile: { id: 9, relativePath: 'a.mkv', size: 1, quality: 'WEBDL-1080p' } }],
      subtitleFiles: async () => [],
      history: async () => ({ items: [] }),
      updateSeries: async (...args: unknown[]) => { continuousNumbering = args[8] as boolean; },
      seriesOrganizePreview: async () => ({ path: '/tv/Show', newPath: null, files: [{ existing: 'a.mkv', new: 'Show - 014 - One.mkv' }] }),
    });
    setupTest({ api });
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;
    expect(text(root, '[data-episode-number]')).toBe('1');

    button(root, 'More').click();
    await settle(fixture);
    button(root, 'Edit…').click();
    await settle(fixture);
    root.querySelector<HTMLInputElement>('[data-continuous]')!.click();
    button(root, 'Save').click();
    await settle(fixture);
    expect(text(root, '[data-episode-number]')).toBe('14 (1)');
    expect(text(root, 'kr-organize-files')).toContain('→ Show - 014 - One.mkv');
  });

  it('organizes the files from the menu after a preview', async () => {
    const api = mockApi({
      series: async (id: number) => ({ id, title: 'Breaking Bad', monitored: true, path: '/library/old', qualityProfileId: 1, seasons: [], numbering: 'Library' }),
      episodes: async () => [],
      subtitleFiles: async () => [],
      history: async () => ({ items: [] }),
      seriesOrganizePreview: async () => ({ path: '/library/old', newPath: '/library/Breaking Bad', files: [{ existing: 'old.mkv', new: 'new.mkv' }] }),
      organizeSeries: async () => ({ id: 'cmd-1' }),
    });
    setupTest({ api });
    const fixture = TestBed.createComponent(SeriesDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;

    button(root, 'More').click();
    await settle(fixture);
    button(root, 'Organize files…').click();
    await settle(fixture);
    expect(api.seriesOrganizePreview).toHaveBeenCalledWith(5);
    expect(text(root, 'kr-organize-files')).toContain('Also rename the series folder');
    expect(text(root, 'kr-organize-files')).toContain('→ new.mkv');

    button(root.querySelector('kr-organize-files')!, 'Organize').click();
    await settle(fixture);
    expect(api.organizeSeries).toHaveBeenCalledWith(5, true);
    expect(root.querySelector('kr-organize-files')).toBeNull();
  });
});
