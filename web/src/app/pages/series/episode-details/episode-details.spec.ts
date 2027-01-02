import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Episode, EpisodeDetails } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { EpisodeDetailsDialog } from './episode-details';

const episode: Episode = {
  id: 7, seasonNumber: 1, episodeNumber: 3, title: "...And the Bag's in the River", overview: 'Walt cleans up.', airDate: '2008-02-10', runtime: 48,
  monitored: true, hasAired: true,
  episodeFile: { id: 70, relativePath: 'Season 01/Breaking Bad - S01E03.mkv', size: 1_500_000_000, quality: 'Bluray-1080p', releaseGroup: 'GRP', dateAdded: '2024-01-02T00:00:00Z' },
};

const details: EpisodeDetails = {
  showTmdbId: 1396, tmdbId: 62087, tvdbId: 349234, imdbId: 'tt1054724', runtime: 48, stillUrl: 'https://image.tmdb.org/t/p/w780/still.jpg',
  rating: 8.3, voteCount: 120,
  guestStars: [{ tmdbId: 1, name: 'Max Arciniega', character: 'Krazy-8' }],
  crew: [{ tmdbId: 10, name: 'Adam Bernstein', jobs: 'Director' }],
};

function create(api = mockApi({
  episodeDetails: async () => details, ratings: async () => null, subtitleLanguages: async () => [{ code: 'en', name: 'English' }, { code: 'es', name: 'Spanish' }],
  wantedSubtitleLanguages: async () => ({ enabled: true, useEmbeddedSubtitles: true, languages: ['en', 'es'] }),
}), role: 'Admin' | 'User' = 'Admin') {
  setupTest({ api, role });
  const fixture = TestBed.createComponent(EpisodeDetailsDialog);
  fixture.componentRef.setInput('seriesId', 5);
  fixture.componentRef.setInput('episode', episode);
  fixture.componentRef.setInput('subtitles', [{ id: 1, episodeFileId: 70, language: 'en', languageName: 'English', hearingImpaired: false }]);
  return { api, fixture, root: fixture.nativeElement as HTMLElement };
}

describe('EpisodeDetailsDialog', () => {
  it('shows the library data together with the TMDB still, score, links, guest stars and crew', async () => {
    const { api, fixture, root } = create();
    await settle(fixture);

    expect(api.episodeDetails).toHaveBeenCalledWith(5, 7);
    expect(root.querySelector('[data-still]')?.getAttribute('src')).toBe(details.stillUrl);
    expect(text(root, '[data-meta]')).toContain('48 min');
    expect(text(root, '[data-meta]')).toContain('★ 8.3');
    expect(text(root, '[data-overview]')).toBe('Walt cleans up.');
    expect(text(root, '[data-file]')).toContain('Breaking Bad - S01E03.mkv');
    expect(text(root, '[data-file]')).toContain('GRP');
    expect(text(root, '[data-subtitles]')).toContain('English');
    expect(text(root, '[data-subtitles]')).toContain('Spanish · missing');
    expect(root.querySelector('a[aria-label="TMDB"]')?.getAttribute('href')).toBe('https://www.themoviedb.org/tv/1396/season/1/episode/3');
    expect(text(root)).toContain('Guest stars');
    expect(text(root)).toContain('Krazy-8');
    expect(text(root)).toContain('Adam Bernstein');
  });

  it('lists other copies of the episode on disk and asks to delete one', async () => {
    const { fixture, root } = create();
    fixture.componentRef.setInput('otherFiles', [
      { relativePath: 'Season 01/Breaking Bad - S01E03 (old).mkv', size: 900_000_000, modified: '2024-01-01T00:00:00Z', quality: 'HDTV-720p', episodes: 'S01E03', episodeIds: [7], problem: null },
    ]);
    const asked: string[] = [];
    fixture.componentInstance.deleteOtherFile.subscribe(p => asked.push(p));
    await settle(fixture);

    expect(text(root, '[data-other-files]')).toContain('Breaking Bad - S01E03 (old).mkv');
    expect(text(root, '[data-other-files]')).toContain('HDTV-720p');
    (root.querySelector('[data-delete-other-file]') as HTMLButtonElement).click();
    expect(asked).toEqual(['Season 01/Breaking Bad - S01E03 (old).mkv']);
  });

  it('shows no other files to plain users', async () => {
    const { fixture, root } = create(undefined, 'User');
    fixture.componentRef.setInput('otherFiles', [
      { relativePath: 'x.mkv', size: 1, modified: '2024-01-01T00:00:00Z', quality: 'Unknown', episodes: 'S01E03', episodeIds: [7], problem: null },
    ]);
    await settle(fixture);
    expect(root.querySelector('[data-other-files]')).toBeNull();
  });

  it('links a downloaded episode to its page in the media server', async () => {
    const { api, fixture, root } = create(mockApi({ episodeDetails: async () => null, episodeLinks: async () => [{ server: 'jellyfin', displayName: 'Jellyfin', url: 'https://tv.example.com/web/#/details?id=ep' }] }));
    await settle(fixture);

    expect(api.episodeLinks).toHaveBeenCalledWith(5, 7);
    expect(root.querySelector('a[data-media-server]')?.getAttribute('href')).toBe('https://tv.example.com/web/#/details?id=ep');
  });

  it('does not look up an episode without a file on the media servers', async () => {
    const { api, fixture, root } = create(mockApi({ episodeDetails: async () => null, episodeLinks: async () => [] }));
    fixture.componentRef.setInput('episode', { ...episode, episodeFile: undefined });
    await settle(fixture);

    expect(api.episodeLinks).not.toHaveBeenCalled();
    expect(root.querySelector('a[data-media-server]')).toBeNull();
  });

  it("shows the media info read from the episode's file", async () => {
    const { api, fixture, root } = create(mockApi({
      episodeDetails: async () => null,
      episodeFileMediaInfo: async () => ({
        durationSeconds: 2880, videoCodec: 'AVC', width: 1920, height: 1080, resolution: '1080p', bitDepth: 8, dynamicRange: null,
        audio: [{ codec: 'AC3', channels: '5.1', language: 'en', languageName: 'English' }], warnings: [],
      }),
    }));
    await settle(fixture);

    expect(api.episodeFileMediaInfo).toHaveBeenCalledWith(5, 70);
    expect(text(root, '[data-video]')).toBe('AVC · 1920×1080 · 1080p · 8-bit');
    expect(text(root, '[data-audio]')).toBe('AC3 5.1 · English');
    expect(text(root, '[data-duration]')).toBe('48 min');
  });

  it('still shows the library data when TMDB has no such episode', async () => {
    const { fixture, root } = create(mockApi({ episodeDetails: async () => null }));
    await settle(fixture);

    expect(root.querySelector('[data-still]')).toBeNull();
    expect(root.querySelector('kr-external-links')).toBeNull();
    expect(text(root, '[data-overview]')).toBe('Walt cleans up.');
    expect(text(root)).not.toContain('Guest stars');
  });

  it('offers searches and subtitles to staff only', async () => {
    const { fixture, root } = create();
    await settle(fixture);
    const interactive = vi.fn();
    fixture.componentInstance.interactive.subscribe(interactive);
    const openMenu = async () => { (root.querySelector('kr-more-menu button') as HTMLButtonElement).click(); await settle(fixture); };
    await openMenu();
    button(root, 'Search releases').click();
    await openMenu();
    expect(interactive).toHaveBeenCalled();
    expect(button(root, 'Subtitles')).toBeTruthy();
    const reencode = vi.fn();
    fixture.componentInstance.reencode.subscribe(reencode);
    button(root, 'Re-encode').click();
    expect(reencode).toHaveBeenCalled();
    await openMenu();
    const reencodeCustom = vi.fn();
    fixture.componentInstance.reencodeCustom.subscribe(reencodeCustom);
    button(root, 'Re-encode with options').click();
    expect(reencodeCustom).toHaveBeenCalled();
    await openMenu();
    const deleteFile = vi.fn();
    fixture.componentInstance.deleteFile.subscribe(deleteFile);
    button(root, 'Delete file').click();
    expect(deleteFile).toHaveBeenCalled();

    TestBed.resetTestingModule();
    const user = create(undefined, 'User');
    await settle(user.fixture);
    expect(() => button(user.root, 'Search')).toThrow();
    expect(user.root.querySelector('kr-more-menu')).toBeNull();
    expect(() => button(user.root, 'Delete file')).toThrow();
  });

  it('does not reload TMDB details when the same episode is refreshed with updated download progress', async () => {
    const { api, fixture, root } = create();
    await settle(fixture);
    expect(api.episodeDetails).toHaveBeenCalledTimes(1);

    fixture.componentRef.setInput('episode', { ...episode, downloadProgress: 42 });
    await settle(fixture);

    expect(api.episodeDetails).toHaveBeenCalledTimes(1);
    expect(root.querySelector('[data-still]')?.getAttribute('src')).toBe(details.stillUrl);
    expect(text(root)).toContain('42%');
  });

  it('lets plain users request a download for an undownloaded episode', async () => {
    const { fixture, root } = create(mockApi({ episodeDetails: async () => null }), 'User');
    fixture.componentRef.setInput('episode', { ...episode, episodeFile: undefined });
    await settle(fixture);

    const requested = vi.fn();
    fixture.componentInstance.requestDownload.subscribe(requested);
    button(root, 'Request download').click();
    expect(requested).toHaveBeenCalled();

    fixture.componentRef.setInput('downloadRequested', true);
    await settle(fixture);
    expect(root.querySelector('[data-episode-requested]')?.textContent).toContain('Download requested');

    // Downloaded episodes don't offer a download request.
    fixture.componentRef.setInput('episode', episode);
    await settle(fixture);
    expect(root.querySelector('[data-request-episode]')).toBeNull();
    expect(root.querySelector('[data-episode-requested]')).toBeNull();
  });
});
