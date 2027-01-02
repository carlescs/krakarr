import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../../core/dialogs';
import { UnsavedChanges } from '../../../core/unsaved-changes';
import { Events } from '../../../core/events';
import { ScheduledTaskInfo } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { settingsRouteMatcher } from '../../../app.routes';
import { SettingsPage } from './settings';

/** The page behind the real settings route, so its tab links navigate. Call `setupTest` with `routed` first. */
async function render(url = '/settings') {
  const harness = await RouterTestingHarness.create();
  const page = await harness.navigateByUrl(url, SettingsPage);
  await settle(harness.fixture);
  return { harness, page, fixture: harness.fixture, el: harness.fixture.nativeElement as HTMLElement };
}

const routed = [provideRouter([{ matcher: settingsRouteMatcher, component: SettingsPage }])];

/** Opens a section the way the sidebar's settings menu does: by navigating to /settings/<id> on the same page. */
async function open(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }, id: string) {
  await TestBed.inject(Router).navigateByUrl(`/settings/${id}`);
  await settle(fixture as never);
}

const task = (t: Partial<ScheduledTaskInfo>): ScheduledTaskInfo => ({
  id: 'rss', name: 'RSS sync', intervalSeconds: 900, lastRun: null, lastDurationSeconds: null, lastSucceeded: null, lastError: null, nextRun: null, isRunning: false, ...t,
});

describe('SettingsPage', () => {
  it('opens the first section under its own URL and keeps the page across sections', async () => {
    const api = setupTest({ providers: routed, api: mockApi({ qualityProfiles: async () => [] }) });
    const { fixture, el, page, harness } = await render();
    expect(TestBed.inject(Router).url).toBe('/settings/media');
    expect(text(el, 'h1')).toBe('Media management');
    expect(api.settings).toHaveBeenCalledWith('media');
    expect(api.settings).toHaveBeenCalledWith('general');

    await open(fixture, 'users');
    expect(el.querySelector('kr-users-settings')).not.toBeNull();
    expect(text(el, 'h1')).toBe('Users');
    // Same page instance, so the settings aren't fetched again and unsaved edits on other sections survive.
    expect(harness.routeDebugElement?.componentInstance).toBe(page);
    expect(api.settings.mock.calls.filter(([section]) => section === 'media')).toHaveLength(1);
  });

  it('holds the re-encoding options, rules and encoders', async () => {
    const api = setupTest({
      providers: routed,
      api: mockApi({ transcodeSettings: async () => ({ enabled: false }), transcodeRules: async () => [] }),
    });
    const { fixture, el } = await render('/settings/reencoding');
    expect(text(el, 'h1')).toBe('Re-encoding');
    expect(el.querySelector('kr-transcode-settings')).not.toBeNull();
    expect(api.transcodeSettings).toHaveBeenCalled();
    await open(fixture, 'reencoding-rules');
    expect(text(el, 'h1')).toBe('Re-encoding rules');
    expect(el.querySelector('kr-transcode-rules')).not.toBeNull();
    await open(fixture, 'encoders');
    expect(el.querySelector('kr-transcode-encoders')).not.toBeNull();
  });

  it('opens the tab named in the URL', async () => {
    setupTest({
      api: mockApi({ health: async () => ({ checkedAt: null, issues: [] }) }),
      providers: [{ provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ tab: 'health' })) } }],
    });
    const fixture = TestBed.createComponent(SettingsPage);
    await settle(fixture);
    expect((fixture.nativeElement as HTMLElement).querySelector('kr-health-settings')).not.toBeNull();
  });

  it('ignores unknown tabs and drops them from the URL', async () => {
    setupTest({ providers: [{ provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ tab: 'unknown' })) } }] });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(SettingsPage);
    await settle(fixture);
    expect(navigate).toHaveBeenCalledWith(['/settings'], { replaceUrl: true });
  });

  it('lists scheduled tasks, runs one and follows live updates', async () => {
    const api = setupTest({
      providers: routed,
      api: mockApi({
        tasks: async () => [task({ lastRun: new Date(Date.now() - 3 * 60_000).toISOString(), lastSucceeded: false, lastDurationSeconds: 2.5 })],
        runTask: async () => undefined,
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'tasks');
    expect(text(el, 'tbody')).toContain('RSS sync');
    expect(text(el, 'tbody')).toContain('Every 15m');
    expect(text(el, 'tbody')).toContain('3m ago (failed)');
    expect(text(el, 'tbody')).toContain('2.5s');

    button(el, 'Run now').click();
    await settle(fixture);
    expect(api.runTask).toHaveBeenCalledWith('rss');

    TestBed.inject(Events).taskUpdated.next(task({ isRunning: true }));
    await settle(fixture);
    expect(text(el, 'tbody')).toContain('Running…');
  });

  it('saves the telemetry settings and shows the export status', async () => {
    const settings = {
      enabled: false, endpoint: 'http://otel:4317', protocol: 'Grpc', headers: null, serviceName: 'krakarr', resourceAttributes: null,
      exportTraces: true, exportMetrics: true, exportLogs: false, traceSampleRatio: 1, metricExportIntervalSeconds: 60, libraryStatsIntervalMinutes: 5,
    };
    let status = { active: false, signals: [] as string[], endpoint: null as string | null, protocol: null as string | null, error: null };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ telemetry: { ...settings }, languages: { preferred: [] } })[section] ?? {},
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        telemetryStatus: async () => status,
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { page, fixture, el } = await render();
    page.telemetryStatusDelayMs = 0;
    await open(fixture, 'telemetry');
    expect(text(el)).toContain('Telemetry is off');

    const protocol = el.querySelector('select') as HTMLSelectElement;
    protocol.value = 'HttpProtobuf';
    protocol.dispatchEvent(new Event('change'));
    const enabled = [...el.querySelectorAll('label')].find(l => l.textContent?.includes('Export telemetry'))!.querySelector('input')!;
    enabled.click();
    await settle(fixture);

    status = { active: true, signals: ['traces', 'metrics'], endpoint: 'http://otel:4318', protocol: 'HttpProtobuf', error: null };
    button(el, 'Save').click();
    await settle(fixture);
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('telemetry', expect.objectContaining({ enabled: true, protocol: 'HttpProtobuf', endpoint: 'http://otel:4318' }));
    expect(text(el)).toContain('Exporting traces, metrics to http://otel:4318 (HTTP)');
  });

  const mockProviders = [
    {
      name: 'opensubtitles', displayName: 'OpenSubtitles', configured: true, media: 'MoviesAndEpisodes',
      description: 'Movies and episodes via OpenSubtitles.com API.', defaultEnabled: true,
      fields: [
        { key: 'apiKey', label: 'API key', type: 'Secret', required: true },
        { key: 'username', label: 'Username (optional)', type: 'Text' },
        { key: 'password', label: 'Password', type: 'Secret' },
      ],
    },
    {
      name: 'subdl', displayName: 'SubDL', configured: true, media: 'MoviesAndEpisodes',
      description: 'Movies and episodes via SubDL.com API.', defaultEnabled: true,
      fields: [{ key: 'apiKey', label: 'API key', type: 'Secret', required: true }],
    },
    { name: 'yifysubtitles', displayName: 'YIFY Subtitles', configured: false, media: 'MoviesOnly', description: 'Movies only.', defaultEnabled: false, fields: [] },
    { name: 'subdivx', displayName: 'Subdivx (SubX)', configured: false, media: 'MoviesAndEpisodes', description: 'Spanish via SubX.', defaultEnabled: false, languagesNote: 'Spanish only', fields: [{ key: 'apiKey', label: 'SubX API key', type: 'Secret', required: true }] },
    { name: 'subtitulamos', displayName: 'Subtitulamos.tv', configured: false, media: 'EpisodesOnly', description: 'Episodes only.', defaultEnabled: false, fields: [] },
    { name: 'gestdown', displayName: 'Addic7ed (Gestdown)', configured: false, media: 'EpisodesOnly', description: 'Episodes only.', defaultEnabled: false, fields: [] },
  ];

  it('saves the whole subtitles tab from the footer', async () => {
    const subtitles = {
      enabled: false, languages: ['en'], hearingImpaired: 'PreferNormal', minimumScoreMovies: 70, minimumScoreEpisodes: 80, searchIntervalHours: 24,
      includeAiTranslated: false, useEmbeddedSubtitles: true, upgradeDays: 7, upgradeBelowScore: 90,
      sync: { automatic: false, belowScore: 90, timeoutSeconds: 300 }, providers: {}, openSubtitles: { enabled: true }, subdl: { enabled: true },
    };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ subtitles: { ...subtitles }, languages: { preferred: [] } })[section] ?? {},
        subtitleLanguages: async () => [{ code: 'en', name: 'English' }],
        subtitleProviders: async () => mockProviders,
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
        subtitleSyncTools: async () => ({ alass: true, ffsubsync: false, ffmpeg: true }),
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'subtitles');
    expect(text(el, '[data-sync-tools]')).toContain('alass · found');
    expect(text(el, '[data-sync-tools]')).toContain('ffsubsync · not found');
    [...el.querySelectorAll('[data-sync-settings] label')].find(l => l.textContent?.includes('Sync new subtitles automatically'))!.querySelector('input')!.click();

    const options = el.querySelector('section.card') as HTMLElement;
    [...options.querySelectorAll('label')].find(l => l.textContent?.includes('Download subtitles automatically'))!.querySelector('input')!.click();
    await settle(fixture);
    expect([...el.querySelectorAll('button')].filter(b => b.textContent?.trim() === 'Save')).toHaveLength(1);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledTimes(1);
    expect(api.saveSettings).toHaveBeenCalledWith('subtitles', expect.objectContaining({ enabled: true, sync: expect.objectContaining({ automatic: true }) }));
  });

  it('follows the providers of plugins without marking the section as edited', async () => {
    const subtitles = {
      enabled: true, languages: ['en'], hearingImpaired: 'PreferNormal', minimumScoreMovies: 70, minimumScoreEpisodes: 80, searchIntervalHours: 24,
      includeAiTranslated: false, useEmbeddedSubtitles: true, upgradeDays: 7, upgradeBelowScore: 90,
      sync: { automatic: false, belowScore: 90, timeoutSeconds: 300 }, providers: {},
    };
    const plugins = (state: string) => ({ kind: 'subtitles', directory: '/plugins', plugins: [{ id: 'sample', state, version: null, error: null, providers: [], bundled: false }] });
    let loaded = true;
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ subtitles: structuredClone(subtitles), languages: { preferred: [] } })[section] ?? {},
        subtitleLanguages: async () => [],
        subtitleProviders: async () => loaded ? [...mockProviders, { name: 'sample', displayName: 'Sample', configured: false, plugin: 'sample', fields: [{ key: 'server', label: 'Server', type: 'Url' }] }] : mockProviders,
        plugins: async () => plugins('Loaded'),
        unloadPlugin: async () => { loaded = false; return plugins('Unloaded'); },
        loadPlugin: async () => { loaded = true; return plugins('Loaded'); },
        saveSettings: async (_: string, value: unknown) => value,
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'subtitles');
    const click = async (label: string) => {
      (el.querySelector(`[aria-label="${label}"]`) as HTMLButtonElement).click();
      await settle(fixture);
      TestBed.inject(UnsavedChanges).check();
      expect(TestBed.inject(UnsavedChanges).sections().size).toBe(0);
    };
    expect(el.querySelector('[data-provider-card="sample"]')).not.toBeNull();
    await click('Unload sample');
    expect(el.querySelector('[data-provider-card="sample"]')).toBeNull();
    await click('Load sample');
    expect(el.querySelector('[data-provider-card="sample"]')).not.toBeNull();

    // A field only this plugin has is saved by its key.
    const server = el.querySelector('#settings-sample-server') as HTMLInputElement;
    server.value = 'https://one.example';
    server.dispatchEvent(new Event('input'));
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('subtitles', expect.objectContaining({
      providers: expect.objectContaining({ sample: expect.objectContaining({ values: { server: 'https://one.example' } }) }),
    }));
  });

  it('tests each subtitle provider on its own', async () => {
    const subtitles = {
      enabled: true, languages: ['en'], hearingImpaired: 'PreferNormal', minimumScoreMovies: 70, minimumScoreEpisodes: 80, searchIntervalHours: 24,
      includeAiTranslated: false, useEmbeddedSubtitles: true, upgradeDays: 7, upgradeBelowScore: 90,
      sync: { automatic: false, belowScore: 90, timeoutSeconds: 300 }, providers: {}, openSubtitles: { enabled: true }, subdl: { enabled: true },
    };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ subtitles: { ...subtitles }, languages: { preferred: [] } })[section] ?? {},
        subtitleLanguages: async () => [{ code: 'en', name: 'English' }],
        subtitleProviders: async () => mockProviders,
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        subtitleSyncTools: async () => ({ alass: false, ffsubsync: false, ffmpeg: false }),
        // OpenSubtitles never answers; the others answer at once.
        testSubtitleProviders: (_: unknown, provider: string) => provider === 'opensubtitles'
          ? new Promise(() => {})
          : Promise.resolve([{ name: provider, success: true, message: `${provider} OK` }]),
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'subtitles');
    const testButton = (provider: string) => el.querySelector(`[data-test-provider="${provider}"]`) as HTMLButtonElement;

    testButton('opensubtitles').click();
    await settle(fixture);
    expect(testButton('opensubtitles').disabled).toBe(true);
    expect(testButton('opensubtitles').textContent).toContain('Testing');
    for (const provider of ['subdl', 'yifysubtitles', 'subdivx', 'subtitulamos', 'gestdown']) expect(testButton(provider).disabled).toBe(false);

    testButton('yifysubtitles').click();
    await settle(fixture);
    expect(api.testSubtitleProviders).toHaveBeenCalledWith(expect.anything(), 'yifysubtitles');
    expect(el.textContent).toContain('yifysubtitles OK');
    expect(el.textContent).not.toContain('subdl OK');
    expect(testButton('opensubtitles').disabled).toBe(true);
    expect(testButton('yifysubtitles').disabled).toBe(false);
  });

  it('saves the download client and automation settings together', async () => {
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) =>
          ({ downloads: { client: 'Embedded', qBittorrent: {}, direct: { maxActive: 3, maxDownloadRateKiB: 0 } }, automation: { rssSyncIntervalMinutes: 15 }, languages: { preferred: [] } })[section] ?? {},
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'downloads');
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('downloads', expect.objectContaining({ client: 'Embedded' }));
    expect(api.saveSettings).toHaveBeenCalledWith('automation', { rssSyncIntervalMinutes: 15 });
  });

  it.each([
    ['http://qbittorrent:8080', true],
    ['http://localhost:8080', false],
    ['http://127.0.0.1:8080', false],
    ['https://qbittorrent.example', false],
    ['', false],
  ])('warns that credentials for %s travel unencrypted: %s', async (url, warned) => {
    setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) =>
          ({ downloads: { client: 'QBittorrent', qBittorrent: { url }, direct: { maxActive: 3, maxDownloadRateKiB: 0 } }, automation: {}, languages: { preferred: [] } })[section] ?? {},
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'downloads');
    expect(el.querySelector('#settings-qbittorrent-webui-url')).not.toBeNull();
    expect(el.querySelector('[data-http-warning]') !== null).toBe(warned);
  });

  it('saves what to do with propers and repacks', async () => {
    const automation = { rssSyncIntervalMinutes: 15, propers: 'PreferAndUpgrade' };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ downloads: { client: 'Embedded', qBittorrent: {}, direct: { maxActive: 3, maxDownloadRateKiB: 0 } }, automation, languages: { preferred: [] } })[section] ?? {},
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'downloads');
    const select = el.querySelector<HTMLSelectElement>('#settings-propers')!;
    expect(select.value).toBe('PreferAndUpgrade');
    select.value = 'Ignore';
    select.dispatchEvent(new Event('change'));
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('automation', { ...automation, propers: 'Ignore' });
  });

  it('shows the backlog search options once it is turned on', async () => {
    const automation = { rssSyncIntervalMinutes: 15, backlogSearchEnabled: false, backlogSearchIntervalHours: 24, backlogSearchMaxItems: 20, backlogSearchCutoffUnmet: true };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ downloads: { client: 'Embedded', qBittorrent: {}, direct: { maxActive: 3, maxDownloadRateKiB: 0 } }, automation, languages: { preferred: [] } })[section] ?? {},
        rootFolders: async () => [], qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render();
    await open(fixture, 'downloads');
    expect(el.querySelector('#backlog-interval')).toBeNull();

    const toggle = [...el.querySelectorAll('label')].find((l) => l.textContent?.includes('Search regularly for missing'))!;
    toggle.querySelector('input')!.click();
    await settle(fixture);
    const items = el.querySelector<HTMLInputElement>('#backlog-max-items')!;
    items.value = '5';
    items.dispatchEvent(new Event('input'));
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('automation', { ...automation, backlogSearchEnabled: true, backlogSearchMaxItems: 5 });
  });

  it('scores custom formats in the quality profile editor', async () => {
    const profile = {
      id: 1, name: 'HD', allowedQualityIds: [16, 17], cutoffQualityId: 17, upgradeAllowed: true, minSizeMb: 0, maxSizeMb: 0,
      formatScores: [{ formatId: 1, score: 100 }], minFormatScore: 0, cutoffFormatScore: 0,
    };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => (section === 'languages' ? { preferred: [] } : {}),
        rootFolders: async () => [], qualityProfiles: async () => [profile], systemStatus: async () => ({}),
        qualities: async () => [{ id: 16, name: 'WEBDL-1080p', source: 'WebDl', resolution: 1080, weight: 16 }, { id: 17, name: 'Bluray-1080p', source: 'Bluray', resolution: 1080, weight: 17 }],
        customFormats: async () => [
          { id: 1, name: 'Atmos', specifications: [] },
          { id: 2, name: 'x265', specifications: [] },
        ],
        saveQualityProfile: async (p: unknown) => p,
      }),
    });
    const { fixture, el } = await render('/settings/profiles');
    button(el, 'HD').click();
    await settle(fixture);

    const score = (name: string) => el.querySelector<HTMLInputElement>(`[data-format-scores] input[aria-label="${name} score"]`)!;
    expect(score('Atmos').value).toBe('100');
    score('Atmos').value = '0';
    score('Atmos').dispatchEvent(new Event('input'));
    score('x265').value = '-50';
    score('x265').dispatchEvent(new Event('input'));
    const cutoff = el.querySelector<HTMLInputElement>('#profile-cutoff-score')!;
    cutoff.value = '200';
    cutoff.dispatchEvent(new Event('input'));
    await settle(fixture);

    button(el.querySelector('[role="dialog"]') as HTMLElement, 'Save').click();
    await settle(fixture);
    expect(api.saveQualityProfile).toHaveBeenCalledWith(expect.objectContaining({ formatScores: [{ formatId: 2, score: -50 }], cutoffFormatScore: 200 }));
  });

  it('previews and saves the movie naming format with the video codec', async () => {
    const media = {
      renameFiles: true, movieFolderFormat: '{Movie Title} ({Release Year})', movieFileFormat: '{Movie Title} ({Release Year}) [{Quality}] [{MediaInfo VideoCodec}]',
      seriesFolderFormat: '{Series Title}', seasonFolderFormat: 'Season {Season}', episodeFileFormat: '{Series Title} - S{Season}E{Episode}', continuousEpisodeFileFormat: '{Series Title} - {Absolute Episode}', dailyEpisodeFileFormat: '{Series Title} - {Air Date}',
      useHardlinks: true, minimumVideoFileSizeMb: 50,
    };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ media: { ...media }, languages: { preferred: [] } })[section] ?? {},
        qualityProfiles: async () => [],
        qualities: async () => [],
        systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render('/settings/media');
    const input = el.querySelector<HTMLInputElement>('#settings-movie-file-format')!;
    expect(input.value).toBe('{Movie Title} ({Release Year}) [{Quality}] [{MediaInfo VideoCodec}]');
    expect(el.querySelector('#settings-transcode-copy-format')).toBeNull();
    expect(text(el)).toContain('Amélie- The Fabulous Destiny (2001) [Bluray-1080p] [HEVC].mkv');
    expect(text(el)).toContain('The Office - 2005-03-24.mkv');

    input.value = '{Movie Title} [{MediaInfo VideoCodec}]';
    input.dispatchEvent(new Event('input'));
    await settle(fixture);
    expect(text(el)).toContain('Amélie- The Fabulous Destiny [HEVC].mkv');

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('media', expect.objectContaining({ movieFileFormat: '{Movie Title} [{MediaInfo VideoCodec}]' }));
  });

  it('saves the recycle bin, and asks for its days only when there is one', async () => {
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ media: { recycleBinPath: null, recycleBinCleanupDays: 7 }, languages: { preferred: [] } })[section] ?? {},
        qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render('/settings/media');
    const days = el.querySelector<HTMLInputElement>('#settings-recycle-bin-cleanup-days')!;
    expect(days.value).toBe('7');
    expect(days.disabled).toBe(true);

    const path = el.querySelector<HTMLInputElement>('#settings-recycle-bin-path')!;
    path.value = '/data/recycle';
    path.dispatchEvent(new Event('input', { bubbles: true }));
    await settle(fixture);
    expect(days.disabled).toBe(false);

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('media', expect.objectContaining({ recycleBinPath: '/data/recycle', recycleBinCleanupDays: 7 }));
  });

  it('saves whether calendar feeds take the API key, and keeps that edit when the key is regenerated', async () => {
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => (section === 'general' ? { apiKey: 'old', instanceName: 'Krakarr', allowApiKeyInFeedUrl: true, requireSecondFactorForStaff: false } : {}),
        qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}), subtitleLanguages: async () => [],
        regenerateApiKey: async () => ({ apiKey: 'new', instanceName: 'Krakarr', allowApiKeyInFeedUrl: true, requireSecondFactorForStaff: false }),
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const { fixture, el } = await render('/settings/general');
    el.querySelectorAll<HTMLInputElement>('input[type="checkbox"]').forEach(box => box.click());
    await settle(fixture);
    expect(text(el)).toContain('Unsaved changes');

    button(el, 'Regenerate').click();
    await settle(fixture);
    expect(el.querySelector<HTMLInputElement>('#settings-own-api-key')!.value).toBe('new');
    expect(text(el)).toContain('Unsaved changes');

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('general', { apiKey: 'new', instanceName: 'Krakarr', allowApiKeyInFeedUrl: false, requireSecondFactorForStaff: true });
    expect(text(el)).not.toContain('Unsaved changes');
  });

  it('marks unsaved edits, keeps them across sections and discards them', async () => {
    const media = { movieFolderFormat: '{Movie Title}', renameFiles: true };
    const api = setupTest({
      providers: routed,
      api: mockApi({
        settings: async (section: string) => ({ media: { ...media }, languages: { preferred: [] } })[section] ?? {},
        qualityProfiles: async () => [], qualities: async () => [], systemStatus: async () => ({}), subtitleLanguages: async () => [],
        saveSettings: async (_: string, value: unknown) => value,
      }),
    });
    const { fixture, el } = await render('/settings/media');
    const unsaved = TestBed.inject(UnsavedChanges);
    const input = () => el.querySelector<HTMLInputElement>('#settings-movie-folder-format')!;
    const edit = async (value: string) => {
      input().value = value;
      input().dispatchEvent(new Event('input', { bubbles: true }));
      await settle(fixture);
    };
    expect(text(el)).not.toContain('Unsaved changes');

    await edit('Other');
    expect(text(el)).toContain('Unsaved changes');
    await open(fixture, 'users');
    expect([...unsaved.sections()]).toEqual(['media']);
    await open(fixture, 'media');
    expect(input().value).toBe('Other');

    button(el, 'Discard').click();
    await settle(fixture);
    expect(input().value).toBe('{Movie Title}');
    expect(unsaved.sections().size).toBe(0);

    await edit('Saved');
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('media', expect.objectContaining({ movieFolderFormat: 'Saved' }));
    expect(unsaved.sections().size).toBe(0);
  });
});
