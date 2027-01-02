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
import { MovieDetailPage } from './movie-detail';

describe('MovieDetailPage', () => {
  const mockEvents = (movieUpdated = new Subject<{ id: number }>()) => ({
    downloads: signal([]), movieUpdated, historyAdded: new Subject(), subtitlesUpdated: new Subject(), requestsUpdated: new Subject(),
  });

  it('reloads and resets per-title state when the id input changes', async () => {
    const api = {
      movie: vi.fn(async (id: number) => ({ id, title: `Movie ${id}`, monitored: true, qualityProfileId: 1, minimumAvailability: 'Released' })),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: mockEvents() },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(MovieDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(MovieDetailPage);
    const page = fixture.componentInstance as unknown as { movie: () => { id: number } | null; editing: { set(v: boolean): void; (): boolean } };
    fixture.componentRef.setInput('id', 1);
    await fixture.whenStable();
    expect(api.movie).toHaveBeenLastCalledWith(1);
    expect(page.movie()?.id).toBe(1);

    page.editing.set(true);
    fixture.componentRef.setInput('id', 2);
    await fixture.whenStable();
    expect(api.movie).toHaveBeenLastCalledWith(2);
    expect(api.subtitleFiles).toHaveBeenLastCalledWith({ movieId: 2 });
    expect(page.movie()?.id).toBe(2);
    expect(page.editing()).toBe(false);
  });

  it('triggers a movie refresh via the API', async () => {
    const api = {
      movie: vi.fn(async (id: number) => ({ id, title: `Movie ${id}`, monitored: true, qualityProfileId: 1, minimumAvailability: 'Released' })),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      refreshMovie: vi.fn(async () => ({ id: 'cmd-1' })),
    };
    const toasts = { error: vi.fn(), show: vi.fn(), success: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: mockEvents() },
        { provide: Toasts, useValue: toasts },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(MovieDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(MovieDetailPage);
    fixture.componentRef.setInput('id', 7);
    await fixture.whenStable();

    await fixture.componentInstance.refresh();
    expect(api.refreshMovie).toHaveBeenCalledWith(7);
    expect(toasts.show).toHaveBeenCalled();
  });

  it('looks the movie up on the media servers and reads its play status once its file is imported', async () => {
    let movieFile: { id: number } | null = null;
    const api = {
      movie: vi.fn(async (id: number) => ({ id, title: `Movie ${id}`, monitored: true, qualityProfileId: 1, minimumAvailability: 'Released', hasFile: !!movieFile, movieFile })),
      qualityProfiles: vi.fn(async () => []),
      history: vi.fn(async () => ({ items: [] })),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      movieLinks: vi.fn(async () => [{ server: 'jellyfin', displayName: 'Jellyfin', url: 'https://jf/web/#/details?id=m' }]),
      moviePlayStatus: vi.fn(async () => [{ server: 'Jellyfin', played: true, playCount: 1 }]),
    };
    const movieUpdated = new Subject<{ id: number }>();
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => true } },
        { provide: Events, useValue: mockEvents(movieUpdated) },
        { provide: Toasts, useValue: { error: vi.fn(), show: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(MovieDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(MovieDetailPage);
    const page = fixture.componentInstance as unknown as { links: () => { url: string | null }[]; playStatus: () => { played: boolean }[] };
    fixture.componentRef.setInput('id', 1);
    await fixture.whenStable();
    expect(api.movieLinks).not.toHaveBeenCalled();
    expect(api.moviePlayStatus).not.toHaveBeenCalled();

    movieFile = { id: 10 };
    movieUpdated.next({ id: 1 });
    await fixture.whenStable();
    await new Promise(r => setTimeout(r));
    expect(api.movieLinks).toHaveBeenCalledWith(1);
    expect(page.links().map(l => l.url)).toEqual(['https://jf/web/#/details?id=m']);
    expect(page.playStatus()).toEqual([expect.objectContaining({ played: true })]);

    // Further updates of the same file don't look it up again.
    movieUpdated.next({ id: 1 });
    await fixture.whenStable();
    expect(api.movieLinks).toHaveBeenCalledTimes(1);
    expect(api.moviePlayStatus).toHaveBeenCalledTimes(1);
  });

  it('lets plain users request a download and tracks open library requests', async () => {
    const downloadReq = { id: 42, kind: 'Download', mediaType: 'Movie', tmdbId: 603, libraryId: 5, title: 'The Matrix', year: 1999, status: 'Pending', requestedById: 2, requestedAt: '2026-01-01T00:00:00Z' };
    const qualityReq = { id: 43, kind: 'Quality', mediaType: 'Movie', tmdbId: 603, libraryId: 5, title: 'The Matrix', year: 1999, status: 'Pending', requestedById: 2, requestedAt: '2026-01-01T00:00:00Z', qualityProfileId: 2, qualityProfileName: 'Ultra-HD' };
    const api = {
      movie: vi.fn(async (id: number) => ({ id, title: 'The Matrix', monitored: false, hasFile: false, qualityProfileId: 1, minimumAvailability: 'Released' })),
      qualityProfiles: vi.fn(async () => [{ id: 1, name: 'HD-1080p' }, { id: 2, name: 'Ultra-HD' }]),
      subtitleFiles: vi.fn(async () => []),
      languages: vi.fn(async () => ({ all: [], preferred: [] })),
      libraryRequests: vi.fn(async () => []),
      requestDownload: vi.fn(async () => downloadReq),
    };
    const toasts = { error: vi.fn(), show: vi.fn(), success: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        { provide: Api, useValue: api },
        { provide: Auth, useValue: { isStaff: () => false } },
        { provide: Events, useValue: mockEvents() },
        { provide: Toasts, useValue: toasts },
        { provide: Router, useValue: { navigateByUrl: vi.fn() } },
      ],
    });
    TestBed.overrideComponent(MovieDetailPage, { set: { template: '', imports: [] } });

    const fixture = TestBed.createComponent(MovieDetailPage);
    const page = fixture.componentInstance as unknown as {
      pendingDownload: () => { id: number } | null;
      pendingQuality: () => { id: number; qualityProfileName?: string } | null;
      requestDownload(): Promise<void>;
      onQualityRequested(req: unknown): void;
    };
    fixture.componentRef.setInput('id', 5);
    await fixture.whenStable();

    expect(api.libraryRequests).toHaveBeenCalledWith('Movie', 5);
    expect(page.pendingDownload()).toBeNull();

    await page.requestDownload();
    expect(api.requestDownload).toHaveBeenCalledWith('Movie', 5);
    expect(page.pendingDownload()?.id).toBe(42);
    expect(toasts.success).toHaveBeenCalled();

    page.onQualityRequested(qualityReq);
    expect(page.pendingQuality()?.qualityProfileName).toBe('Ultra-HD');
  });

  it('renders the real template for staff with file, subtitles, history, interactive search, edit and delete', async () => {
    const api = mockApi({
      movie: async (id: number) => ({
        id, title: 'The Matrix', year: 1999, runtime: 136, status: 'Released',
        monitored: true, isAvailable: true, hasFile: true, qualityProfileId: 1, libraryId: 1,
        minimumAvailability: 'Released', path: '/movies/The Matrix (1999)',
        overview: 'A computer hacker learns about the true nature of reality.',
        tmdbId: 603, imdbId: 'tt0133093',
        omdb: { rated: 'R', imdbRating: '8.7', plot: 'Plot' },
        releases: [{ type: 'Theatrical', date: '1999-03-31', region: 'US' }],
        movieFile: {
          id: 10, relativePath: 'The Matrix (1999).mkv', size: 12_000_000_000,
          quality: 'Bluray-1080p', releaseGroup: 'SPARKS', dateAdded: '2026-01-01T00:00:00Z',
          mediaInfo: { videoCodec: 'x265', width: 1920, height: 1080, audio: [{ codec: 'AAC', channels: 6, language: 'eng' }], warnings: [] },
        },
      }),
      libraries: async () => [testLibrary(1, 'Movies', 'Movie'), testLibrary(3, '4K Movies', 'Movie')],
      qualityProfiles: async () => [{ id: 1, name: 'HD-1080p' }, { id: 2, name: 'Ultra-HD' }],
      history: async () => ({
        items: [
          { id: 1, eventType: 'Imported', sourceTitle: 'Matrix.mkv', quality: 'Bluray-1080p', date: '2026-01-01T00:00:00Z' },
          { id: 2, eventType: 'Grabbed', sourceTitle: 'Matrix.nzb', quality: 'Bluray-1080p', date: '2026-01-01T00:00:00Z', message: 'Sent to client' },
          { id: 3, eventType: 'SubtitleDownloaded', sourceTitle: 'en.srt', quality: '', date: '2026-01-01T00:00:00Z' },
          { id: 4, eventType: 'DownloadFailed', sourceTitle: 'bad.nzb', quality: 'WEBDL-1080p', date: '2026-01-01T00:00:00Z' },
        ],
      }),
      subtitleFiles: async () => [{ id: 1, language: 'en', forced: false, provider: 'opensubtitles' }],
      languages: async () => ({ all: [{ code: 'en', name: 'English' }], preferred: ['en'] }),
      movieLinks: async () => [{ server: 'jellyfin', displayName: 'Jellyfin', url: 'https://jf/item/1' }],
      moviePlayStatus: async () => [{ server: 'Jellyfin', played: true, playCount: 1 }],
      searchMovie: async () => undefined,
      searchSubtitles: async () => undefined,
      updateMovie: async () => undefined,
      deleteMovie: async () => undefined,
      deleteMovieFile: async () => undefined,
      movieReleasesStream: async (_id: number, onEvent: (ev: unknown) => void) => {
        onEvent({
          type: 'indexers',
          indexers: [{ indexerId: 1, indexerName: 'Indexer1', status: 'Pending' }],
        });
        onEvent({
          type: 'releases',
          indexer: { indexerId: 1, indexerName: 'Indexer1', status: 'Succeeded', count: 1 },
          releases: [{
            approved: true, rejections: [], quality: 'Bluray-1080p', qualityWeight: 10,
            languages: ['en'], customFormats: ['x265'], customFormatScore: 50,
            release: { guid: 'g1', title: 'The.Matrix.1999.1080p.BluRay.x265', indexerId: 1, indexerName: 'Indexer1', size: 8_000_000_000, seeders: 20, peers: 25 },
          }],
        });
      },
      grabMovieRelease: async () => undefined,
    });
    setupTest({ api });

    const fixture = TestBed.createComponent(MovieDetailPage);
    fixture.componentRef.setInput('id', 1);
    await settle(fixture);

    const root = fixture.nativeElement as HTMLElement;
    expect(text(root, 'h1')).toContain('The Matrix (1999)');
    expect(root.querySelector('[data-rated]')?.textContent).toContain('R');
    expect(root.querySelector('[data-media-server="jellyfin"]')).toBeTruthy();
    expect(root.textContent).toContain('Downloaded · Bluray-1080p');
    expect(root.textContent).toContain('SPARKS');
    expect(root.textContent).toContain('Sent to client');

    // Trigger autoSearch & searchSubtitles
    button(root, 'Search & download').click();
    await settle(fixture);
    expect(api.searchMovie).toHaveBeenCalledWith(1);

    // Interactive search modal & grab
    const page = fixture.componentInstance as unknown as {
      interactiveSearch(): Promise<void>;
      editing: { set(v: boolean): void };
      confirmDelete: { set(v: boolean): void };
      confirmDeleteFile: { set(v: boolean): void };
      openSubtitles(lang: string | null): void;
      toggleMonitored(): Promise<void>;
      saveEdit(): Promise<void>;
      delete(): Promise<void>;
    };
    await page.interactiveSearch();
    await settle(fixture);
    expect(root.textContent).toContain('The.Matrix.1999.1080p.BluRay.x265');
    button(root, 'Grab').click();
    await settle(fixture);
    expect(api.grabMovieRelease).toHaveBeenCalled();

    // Edit modal
    page.editing.set(true);
    await settle(fixture);
    expect(root.textContent).toContain('Edit The Matrix');
    await page.saveEdit();
    await settle(fixture);
    expect(api.updateMovie).toHaveBeenCalled();

    // Delete file modal
    page.confirmDeleteFile.set(true);
    await settle(fixture);
    expect(root.textContent).toContain('Delete movie file');
    page.confirmDeleteFile.set(false);
    await settle(fixture);

    // Delete movie modal
    const router = TestBed.inject(Router);
    const navSpy = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
    page.confirmDelete.set(true);
    await settle(fixture);
    expect(root.textContent).toContain('Delete The Matrix');
    await page.delete();
    expect(api.deleteMovie).toHaveBeenCalledWith(1, false);
    expect(navSpy).toHaveBeenCalled();
  });

  it('renders the real template for plain users with not-released and request states', async () => {
    const api = mockApi({
      movie: async (id: number) => ({
        id, title: 'Upcoming Film', year: 2027, status: 'InCinemas',
        monitored: true, isAvailable: false, hasFile: false, qualityProfileId: 1, libraryId: 1,
        minimumAvailability: 'Physical', releases: [],
      }),
      qualityProfiles: async () => [{ id: 1, name: 'HD' }, { id: 2, name: 'UHD' }],
      subtitleFiles: async () => [],
      languages: async () => ({ all: [], preferred: ['en'] }),
      libraryRequests: async () => [],
      requestDownload: async () => ({ id: 99, kind: 'Download', mediaType: 'Movie', libraryId: 5, status: 'Pending' }),
    });
    setupTest({ api, role: 'User' });

    const fixture = TestBed.createComponent(MovieDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-not-released]')).toBeTruthy();
    expect(root.querySelector('[data-request-download]')).toBeTruthy();
    expect(root.querySelector('[data-request-quality]')).toBeTruthy();

    button(root, 'Request download').click();
    await settle(fixture);
    expect(api.requestDownload).toHaveBeenCalledWith('Movie', 5);
    expect(root.textContent).toContain('Download requested');
  });

  it('says when the page cannot load, and loads it on retry', async () => {
    const api = mockApi({ movie: async () => { throw new HttpErrorResponse({ status: 404 }); } });
    setupTest({ api });
    const fixture = TestBed.createComponent(MovieDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el, 'h1')).toBe('Movie not found');

    api.movie.mockRejectedValue(new HttpErrorResponse({ status: 0 }));
    fixture.componentRef.setInput('id', 6);
    await settle(fixture);
    expect(text(el, 'h1')).toBe("Couldn't load this page");

    api.movie.mockReturnValue(new Promise(() => { /* still loading */ }));
    button(el, 'Try again').click();
    await settle(fixture);
    expect(text(el)).toBe('Loading…');
    expect(api.movie).toHaveBeenCalledTimes(3);
  });

  it('organizes the files from the menu after a preview', async () => {
    const api = mockApi({
      movie: async (id: number) => ({ id, title: 'The Matrix', monitored: true, path: '/library/old', qualityProfileId: 1, minimumAvailability: 'Released', releases: [] }),
      subtitleFiles: async () => [],
      history: async () => ({ items: [] }),
      movieOrganizePreview: async () => ({ path: '/library/old', newPath: '/library/The Matrix', files: [{ existing: 'old.mkv', new: 'new.mkv' }] }),
      organizeMovie: async () => ({ id: 'cmd-1' }),
    });
    setupTest({ api });
    const fixture = TestBed.createComponent(MovieDetailPage);
    fixture.componentRef.setInput('id', 5);
    await settle(fixture);
    const root = fixture.nativeElement as HTMLElement;

    button(root, 'More').click();
    await settle(fixture);
    button(root, 'Organize files…').click();
    await settle(fixture);
    expect(api.movieOrganizePreview).toHaveBeenCalledWith(5);
    expect(text(root, 'kr-organize-files')).toContain('Also rename the movie folder');
    expect(text(root, 'kr-organize-files')).toContain('→ new.mkv');

    button(root.querySelector('kr-organize-files')!, 'Organize').click();
    await settle(fixture);
    expect(api.organizeMovie).toHaveBeenCalledWith(5, true);
    expect(root.querySelector('kr-organize-files')).toBeNull();
  });
});
