import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Api, SettingsMap, errorMessage } from '../../../core/api';
import { Events } from '../../../core/events';
import {
  AutomationSettings, Language, SubtitleProvider, SubtitleProviderMedia, SubtitleProviderName, SubtitleProviderSettings, SubtitleSettings, SubtitleSyncTools, DownloadClientKind, DownloadClientSettings, DownloadClientTestResult, GeneralSettings, MediaManagementSettings, MetadataSettings, OtlpProtocol, Quality,
  CustomFormat, QualityProfile, ScheduledTaskInfo, SystemStatus, TelemetrySettings, TelemetryStatus,
} from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Toasts } from '../../../core/toast';
import { Modal } from '../../../shared/modal/modal';
import { TableSort } from '../../../core/table-sort';
import { SortHeader } from '../../../shared/sort-header/sort-header';
import { LanguagePicker } from '../../../shared/language-picker/language-picker';
import { SubtitleLanguages } from '../../../core/subtitles';
import { Languages } from '../../../core/languages';
import { UsersSettings } from '../users/users';
import { HealthSettings } from '../health/health';
import { BackupSettingsPanel } from '../backups/backups';
import { DatabaseSettings } from '../database/database';
import { LibrarySettings } from '../libraries/libraries';
import { NotificationAgents } from '../notification-agents/notification-agents';
import { MediaServerSettings } from '../media-servers/media-servers';
import { CustomFormats } from '../custom-formats/custom-formats';
import { SETTINGS_SECTIONS, SettingsTab, settingsTitle } from '../../../core/settings-nav';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';
import { Plugins } from '../../../shared/plugins/plugins';
import { TranscodeSettingsForm } from '../transcode-settings/transcode-settings';
import { TranscodeRules } from '../transcode-rules/transcode-rules';
import { TranscodeEncoders } from '../transcode-encoders/transcode-encoders';
import { SavedValues, UnsavedChanges } from '../../../core/unsaved-changes';

interface TokenDoc { token: string; description: string; example: string; }

const NAMING_TOKENS: { title: string; usedIn: string; tokens: TokenDoc[] }[] = [
  {
    title: 'Movie tokens',
    usedIn: 'Movie folder and movie file formats ({Quality} and {Release Group} only in the file format).',
    tokens: [
      { token: 'Movie Title', description: 'Title in the metadata language', example: 'Amélie: The Fabulous Destiny' },
      { token: 'Movie CleanTitle', description: 'Title with only letters, digits and spaces', example: 'Amélie The Fabulous Destiny' },
      { token: 'Original Title', description: 'Title in the original language (falls back to the title)', example: 'Le Fabuleux Destin d’Amélie Poulain' },
      { token: 'Release Year', description: 'Year of release', example: '2001' },
      { token: 'Quality', description: 'Quality of the file', example: 'Bluray-1080p' },
      { token: 'Release Group', description: 'Group that made the release, when known', example: 'KRK' },
      { token: 'TmdbId', description: 'TMDB id', example: '194' },
      { token: 'ImdbId', description: 'IMDb id, when known', example: 'tt0211915' },
    ],
  },
  {
    title: 'Series tokens',
    usedIn: 'Series folder (series tokens and ids), season folder ({Season} only) and episode file formats (all).',
    tokens: [
      { token: 'Series Title', description: 'Series title', example: 'The Office' },
      { token: 'Series CleanTitle', description: 'Title with only letters, digits and spaces', example: 'The Office' },
      { token: 'Series Year', description: 'Year the series started (empty when the title already ends with a year)', example: '2005' },
      { token: 'Season', description: 'Season number, two digits', example: '01' },
      { token: 'Episode', description: 'Episode number, two digits; several episodes as 01-E02', example: '01' },
      { token: 'Absolute Episode', description: 'Running number across seasons, three digits; consecutive episodes as 014-015. Empty for specials', example: '014' },
      { token: 'Air Date', description: 'Date the episode aired. Empty when unknown, or when a file holds episodes of several days', example: '2005-03-24' },
      { token: 'Episode Title', description: 'Episode title; several episodes joined with " + "', example: 'Pilot' },
      { token: 'Quality', description: 'Quality of the file', example: 'WEBDL-1080p' },
      { token: 'Release Group', description: 'Group that made the release, when known', example: 'KRK' },
      { token: 'TmdbId', description: 'TMDB id, when known', example: '2316' },
      { token: 'TvdbId', description: 'TheTVDB id, when known', example: '73244' },
      { token: 'ImdbId', description: 'IMDb id, when known', example: 'tt0386676' },
    ],
  },
  {
    title: 'Media info tokens',
    usedIn: 'Movie and episode file formats. Read from the file itself; empty when it can\'t be read.',
    tokens: [
      { token: 'MediaInfo VideoCodec', description: 'Video codec', example: 'HEVC' },
      { token: 'MediaInfo VideoBitDepth', description: 'Video bit depth', example: '10' },
      { token: 'MediaInfo VideoDynamicRange', description: 'HDR10, HDR10+, HLG, DV, DV HDR10 or DV HDR10+; empty for SDR', example: 'HDR10' },
      { token: 'MediaInfo Resolution', description: 'Real resolution of the video', example: '2160p' },
      { token: 'MediaInfo AudioCodec', description: 'Codec of the first audio track', example: 'EAC3 Atmos' },
      { token: 'MediaInfo AudioChannels', description: 'Channels of the first audio track', example: '5.1' },
      { token: 'MediaInfo AudioLanguages', description: 'Tagged audio languages, joined with "+"', example: 'EN+ES' },
      { token: 'MediaInfo Simple', description: 'Video and audio codec', example: 'HEVC EAC3 Atmos' },
    ],
  },
];

function sampleValues(tokens: TokenDoc[]): Record<string, string> {
  return Object.fromEntries(tokens.map(t => [t.token, t.example]));
}

/** Mirrors Krakarr.Media.Files.FileNameBuilder: expand tokens, drop empty brackets, sanitize. */
export function buildName(format: string, values: Record<string, string>): string {
  let result = format.replace(/\{([^{}]+)\}/g, (m, key: string) => (key in values ? values[key] : m));
  result = result.replace(/\[\s*\]|\(\s*\)/g, '');
  result = result.replaceAll(':', '-').replace(/[<>"|?*\\/\u0000-\u001f]/g, '').trim();
  while (result.endsWith('.')) result = result.slice(0, -1);
  return result.replace(/\s{2,}/g, ' ').trim();
}

/** Subtitle provider fields stored as properties of `SubtitleProviderSettings`. */
const STANDARD_FIELDS = ['apiKey', 'username', 'password'];

type Tab = SettingsTab;

@Component({
  selector: 'kr-settings',
  imports: [RouterLink, LanguagePicker, FormsModule, Modal, UsersSettings, LibrarySettings, HealthSettings, BackupSettingsPanel, DatabaseSettings, MediaServerSettings, NotificationAgents, SortHeader, CustomFormats, PluginFields, Plugins, TranscodeSettingsForm, TranscodeRules, TranscodeEncoders],
  templateUrl: './settings.html',
  host: {
    // After the forms' own handlers, as events bubble up to the page.
    '(input)': 'unsaved.check()',
    '(change)': 'unsaved.check()',
    '(click)': 'unsaved.check()',
    '(window:beforeunload)': 'onBeforeUnload($event)',
  },
  styleUrl: './settings.scss',
})
export class SettingsPage implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);

  /** The sections, listed in the sidebar's settings menu (see the shell); each opens at /settings/<id>. */
  protected readonly tabs = SETTINGS_SECTIONS;
  protected readonly tab = signal<Tab>('media');
  protected readonly title = computed(() => settingsTitle(this.tabs.find(t => t.id === this.tab())!));

  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly qualities = signal<Quality[]>([]);
  protected readonly media = signal<MediaManagementSettings | null>(null);
  protected readonly downloads = signal<DownloadClientSettings | null>(null);
  protected readonly automation = signal<AutomationSettings | null>(null);
  protected readonly metadata = signal<MetadataSettings | null>(null);
  protected readonly general = signal<GeneralSettings | null>(null);
  protected readonly status = signal<SystemStatus | null>(null);
  protected readonly profileForm = signal<QualityProfile | null>(null);
  /** Custom formats the profile editor scores. */
  protected readonly customFormats = signal<CustomFormat[]>([]);
  protected readonly clientOptions: { id: DownloadClientKind; label: string; description: string }[] = [
    { id: 'Embedded', label: 'Built-in', description: 'Krakarr downloads torrents itself. Nothing else to run.' },
    { id: 'QBittorrent', label: 'qBittorrent', description: 'Use an existing qBittorrent via its WebUI; only tagged torrents are managed.' },
  ];
  protected readonly clientTest = signal<DownloadClientTestResult | null>(null);
  protected readonly subtitles = signal<SubtitleSettings | null>(null);
  protected readonly subtitleProviders = signal<SubtitleProvider[]>([]);
  /** Which subtitle sync tools the server found (null while loading). */
  protected readonly syncTools = signal<SubtitleSyncTools | null>(null);
  protected readonly telemetry = signal<TelemetrySettings | null>(null);
  protected readonly telemetryStatus = signal<TelemetryStatus | null>(null);
  protected readonly saving = signal(false);
  /** Tabs whose settings are saved with the footer's Save button, once they have loaded. */
  protected readonly saveable = computed(() => {
    switch (this.tab()) {
      case 'media': return !!this.media();
      case 'general': return !!this.general();
      case 'downloads': return !!this.downloads() || !!this.automation();
      case 'subtitles': return !!this.subtitles();
      case 'metadata': return !!this.metadata();
      case 'telemetry': return !!this.telemetry();
      default: return false;
    }
  });
  protected readonly unsaved = inject(UnsavedChanges);
  private readonly saved = new SavedValues<SettingsMap>();
  /** The footer's section has edits. */
  protected readonly dirty = computed(() => this.unsaved.sections().has(this.tab()));
  /** Wait after saving before reading the status: the server restarts the exporters in the background. */
  telemetryStatusDelayMs = 1500;
  protected readonly languages = signal<Language[]>([]);
  protected readonly languageCatalog = inject(Languages);
  private readonly subtitleLanguages = inject(SubtitleLanguages);
  protected wantedLanguages: string[] = [];
  /** Last test result per subtitle provider. */
  protected readonly subtitleTests = signal<Partial<Record<SubtitleProviderName, { success: boolean; message: string }>>>({});
  /** Subtitle providers being tested; each Test button only waits for its own provider. */
  protected readonly testingSubtitles = signal<ReadonlySet<SubtitleProviderName>>(new Set());
  protected readonly testingClient = signal(false);
  protected readonly selectableQualities = computed(() => this.qualities().filter(q => q.id !== 0));
  protected readonly tokenDocs = NAMING_TOKENS;
  protected readonly sampleMovie = { ...sampleValues(NAMING_TOKENS[0].tokens), ...sampleValues(NAMING_TOKENS[2].tokens) };
  protected readonly sampleEpisode = { ...sampleValues(NAMING_TOKENS[1].tokens), ...sampleValues(NAMING_TOKENS[2].tokens) };
  protected readonly sampleMultiEpisode = { ...this.sampleEpisode, 'Episode': '01-E02', 'Episode Title': 'Pilot + Diversity Day' };
  /** Client-side approximation of the server's FileNameBuilder, for the examples under each format. */
  protected example(format: string, values: Record<string, string>) { return buildName(format ?? '', values); }
  protected readonly tasks = signal<ScheduledTaskInfo[]>([]);
  protected readonly taskSort = new TableSort(this.tasks, {
    name: t => t.name,
    interval: t => t.intervalSeconds,
    lastRun: {
      value: t => {
        if (t.isRunning) return Number.MAX_SAFE_INTEGER;
        return t.lastRun ? Date.parse(t.lastRun) : null;
      },
      desc: true,
    },
    duration: { value: t => t.lastDurationSeconds, desc: true },
    nextRun: t => t.isRunning || !t.nextRun ? null : Date.parse(t.nextRun),
  });
  /** Tasks whose "Run now" request is in flight, so the button can't be clicked twice. */
  protected readonly starting = signal(new Set<string>());
  /** Ticks so relative times ("in 4m") stay current. */
  private readonly now = signal(Date.now());

  constructor() {
    // These forms belong to the page, so their edits stay while other sections are open.
    const kept = { keptAcrossSections: true };
    this.unsaved.track('media', () => this.saved.changed('media', this.media()), kept);
    this.unsaved.track('downloads', () => this.saved.changed('downloads', this.downloads()) || this.saved.changed('automation', this.automation()), kept);
    this.unsaved.track('metadata', () => this.saved.changed('metadata', this.metadata()), kept);
    this.unsaved.track('telemetry', () => this.saved.changed('telemetry', this.telemetry()), kept);
    this.unsaved.track('general', () => this.saved.changed('general', this.general()), kept);
    this.unsaved.track('profiles', () => this.saved.changed('languages', { preferred: this.wantedLanguages }), kept);
    this.unsaved.track('subtitles', () => this.subtitlesChanged(), kept);
  }

  ngOnInit() {
    // Each tab has its own URL, /settings/<tab>, so sections can be linked and bookmarked.
    // The page stays alive while the tab changes (one route matches both), so unsaved edits on other tabs survive.
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(params => {
      const wanted = params.get('tab');
      // /settings opens the first section under its own URL, so the sidebar's settings menu marks it.
      if (!wanted) void this.router.navigate(['/settings', 'media'], { replaceUrl: true });
      else if (this.tabs.some(t => t.id === wanted)) this.tab.set(wanted as Tab);
      else void this.router.navigate(['/settings'], { replaceUrl: true });
    });
    this.events.taskUpdated.pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(t => this.tasks.update(list => list.map(x => (x.id === t.id ? t : x))));
    const tick = setInterval(() => this.now.set(Date.now()), 15_000);
    this.destroyRef.onDestroy(() => clearInterval(tick));
    void this.load();
  }

  /** The browser asks before closing or reloading the tab with unsaved edits. */
  protected onBeforeUnload(event: BeforeUnloadEvent) {
    this.unsaved.check();
    if (this.unsaved.sections().size > 0) event.preventDefault();
  }

  private subtitlesChanged(): boolean {
    const current = this.subtitles();
    const saved = this.saved.get('subtitles');
    if (!current || !saved) return false;
    // Providers missing from the stored settings are filled in with defaults at some point after loading: not an edit.
    const filled = structuredClone(current);
    this.ensureProviderEntries(filled, this.subtitleProviders());
    this.ensureProviderEntries(saved, this.subtitleProviders());
    // Nor is the entry of a provider that went away with its plugin before it was ever saved.
    for (const name of Object.keys(filled.providers)) if (!saved.providers[name]) delete filled.providers[name];
    const values = new SavedValues<SettingsMap>();
    values.set('subtitles', saved);
    return values.changed('subtitles', filled);
  }

  /** Puts the current section back to what is saved. */
  protected discard() {
    switch (this.tab()) {
      case 'media': this.media.set(this.saved.get('media') ?? null); break;
      case 'downloads':
        this.downloads.set(this.saved.get('downloads') ?? null);
        this.automation.set(this.saved.get('automation') ?? null);
        this.clientTest.set(null);
        break;
      case 'subtitles': this.subtitles.set(this.saved.get('subtitles') ?? null); break;
      case 'metadata': this.metadata.set(this.saved.get('metadata') ?? null); break;
      case 'telemetry': this.telemetry.set(this.saved.get('telemetry') ?? null); break;
      case 'general': this.general.set(this.saved.get('general') ?? null); break;
      case 'profiles': this.wantedLanguages = this.saved.get('languages')?.preferred ?? []; break;
    }
    this.unsaved.check();
  }

  private async load() {
    this.api.tasks().then(t => this.tasks.set(t), () => {});
    this.api.customFormats().then(f => this.customFormats.set(f), () => {});
    const [profiles, qualities, media, downloads, automation, metadata, general, status] = await Promise.all([
      this.api.qualityProfiles(), this.api.qualities(), this.api.settings('media'),
      this.api.settings('downloads'), this.api.settings('automation'), this.api.settings('metadata'),
      this.api.settings('general'), this.api.systemStatus(),
    ]);
    this.profiles.set(profiles);
    this.qualities.set(qualities);
    this.media.set(media);
    this.downloads.set(downloads);
    this.automation.set(automation);
    this.metadata.set(metadata);
    this.saved.set('media', media);
    this.saved.set('downloads', downloads);
    this.saved.set('automation', automation);
    this.saved.set('metadata', metadata);
    this.general.set(general);
    this.saved.set('general', general);
    this.status.set(status);
    this.api.settings('languages').then(l => {
      this.wantedLanguages = l.preferred;
      this.saved.set('languages', { preferred: l.preferred });
    }, () => {});
    this.api.settings('telemetry').then(t => {
      this.telemetry.set(t);
      this.saved.set('telemetry', t);
    }, () => {});
    this.api.telemetryStatus().then(s => this.telemetryStatus.set(s), () => {});
    this.languageCatalog.load().catch(() => { /* Optional catalogue: until it loads, codes show instead of names; the next load retries. */ });
    const [subs, langs] = await Promise.all([this.api.settings('subtitles'), this.api.subtitleLanguages()]);
    if (subs) {
      subs.providers ??= {};
      subs.sync ??= { automatic: false, belowScore: 90, timeoutSeconds: 300 };
    }
    this.api.subtitleSyncTools().then(t => this.syncTools.set(t), () => {});
    this.loadSubtitleProviders();
    this.subtitles.set(subs);
    this.saved.set('subtitles', subs);
    this.languages.set(langs);
  }

  /** Also after plugins were loaded or unloaded; unsaved edits stay. */
  protected loadSubtitleProviders() {
    this.api.subtitleProviders().then(list => {
      this.subtitleProviders.set(list);
      const current = this.subtitles();
      if (current) this.ensureProviderEntries(current, list);
    }, () => {});
  }

  /** Compact duration without zero parts: "30m", "1d", "1h 30m", "4.2s". */
  protected duration(seconds: number, precise = false) {
    if (precise && seconds < 10) return seconds < 0.1 ? '< 0.1s' : `${seconds.toFixed(1)}s`;
    const s = Math.round(seconds);
    const parts = [[Math.floor(s / 86400), 'd'], [Math.floor((s % 86400) / 3600), 'h'], [Math.floor((s % 3600) / 60), 'm'], [s % 60, 's']] as const;
    const first = parts.findIndex(([n]) => n > 0);
    if (first < 0) return '0s';
    return parts.slice(first, first + 2).filter(([n]) => n > 0).map(([n, u]) => `${n}${u}`).join(' ');
  }

  /** "3m ago" / "in 4m", re-rendered while the page is open. */
  protected when(iso: string) {
    this.now(); // re-evaluate on each tick
    const seconds = (new Date(iso).getTime() - Date.now()) / 1000;
    if (Math.abs(seconds) < 30) return seconds > 0 ? 'soon' : 'just now';
    return seconds > 0 ? `in ${this.duration(seconds)}` : `${this.duration(-seconds)} ago`;
  }

  /** Like {@link when} for past times; clock skew between browser and server never makes them "soon". */
  protected ago(iso: string) {
    this.now();
    const seconds = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
    return seconds < 30 ? 'just now' : `${this.duration(seconds)} ago`;
  }

  async runTask(task: ScheduledTaskInfo) {
    this.starting.update(s => new Set(s).add(task.id));
    try {
      await this.api.runTask(task.id);
      this.toasts.success(`${task.name} started`);
      this.tasks.set(await this.api.tasks());
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.starting.update(s => { const next = new Set(s); next.delete(task.id); return next; });
    }
  }

  /** "es-ES" → "ES", used as the release region placeholder. */
  protected regionFromLanguage(language: string) { return /^[a-z]{2,3}-([A-Za-z]{2})$/.exec(language?.trim() ?? '')?.[1].toUpperCase() ?? ''; }
  protected languageName(code: string) { return this.languages().find(l => l.code === code)?.name ?? code; }
  protected addLanguage(list: string[], code: string) { return code && !list.includes(code) ? [...list, code] : list; }
  protected removeLanguage(list: string[], code: string) { return list.filter(c => c !== code); }

  /** True for an http:// URL to another host, where the credentials sent with each request can be read on the way. */
  protected sendsSecretsInClear(url: string | null | undefined) {
    if (!url || !URL.canParse(url)) return false;
    const { protocol, hostname } = new URL(url);
    return protocol === 'http:' && !/^(localhost|127(\.\d+){3}|\[::1\])$/.test(hostname);
  }

  protected isTestingSubtitles(provider: SubtitleProviderName) { return this.testingSubtitles().has(provider); }
  protected isTestingAnySubtitles() { return this.testingSubtitles().size > 0; }

  private ensureProviderEntries(subs: SubtitleSettings, providers: SubtitleProvider[]) {
    subs.providers ??= {};
    for (const p of providers) {
      if (!subs.providers[p.name]) subs.providers[p.name] = this.defaultEntry(subs, p);
      if (this.extraFields(p).length) subs.providers[p.name].values ??= {};
    }
  }

  private defaultEntry(subs: SubtitleSettings, p: SubtitleProvider): SubtitleProviderSettings {
    if (p.name === 'opensubtitles' && subs.openSubtitles) return { ...subs.openSubtitles };
    if (p.name === 'subdl' && subs.subdl) return { ...subs.subdl };
    if (p.name === 'gestdown' && subs.gestdown) return { ...subs.gestdown };
    return { enabled: p.defaultEnabled ?? false };
  }

  /** The API key and account are properties of a provider's settings; any other field it declares is in their `values`. */
  protected standardFields(provider: SubtitleProvider) { return (provider.fields ?? []).filter(f => STANDARD_FIELDS.includes(f.key)); }
  protected extraFields(provider: SubtitleProvider) { return (provider.fields ?? []).filter(f => !STANDARD_FIELDS.includes(f.key)); }
  protected standardValues(cfg: SubtitleProviderSettings) { return cfg as unknown as Record<string, unknown>; }

  protected providerSettings(subs: SubtitleSettings, provider: SubtitleProvider): SubtitleProviderSettings {
    subs.providers ??= {};
    if (!subs.providers[provider.name]) {
      this.ensureProviderEntries(subs, [provider]);
    }
    return subs.providers[provider.name];
  }

  protected isProviderReady(subs: SubtitleSettings, provider: SubtitleProvider): boolean {
    const cfg = this.providerSettings(subs, provider);
    if (!cfg.enabled) return false;
    const filled = (value: unknown) => typeof value === 'string' ? !!value.trim() : value !== undefined && value !== null;
    return (provider.fields ?? []).every(f => !f.required || filled(STANDARD_FIELDS.includes(f.key) ? this.standardValues(cfg)[f.key] : cfg.values?.[f.key]));
  }

  protected providerStatus(subs: SubtitleSettings, provider: SubtitleProvider): { label: string; cls: string } {
    const cfg = this.providerSettings(subs, provider);
    if (!cfg.enabled) return { label: 'Off', cls: 'bg-surface-700 text-slate-400' };
    if (this.isProviderReady(subs, provider)) return { label: 'Ready', cls: 'bg-emerald-500/15 text-emerald-300' };
    return { label: 'Needs key', cls: 'bg-amber-500/15 text-amber-300' };
  }

  protected activeProviderCount(subs: SubtitleSettings): number {
    return this.subtitleProviders().filter(p => this.isProviderReady(subs, p)).length;
  }

  protected mediaLabel(media?: SubtitleProviderMedia): string {
    switch (media) {
      case 'MoviesOnly': return 'Movies only';
      case 'EpisodesOnly': return 'TV only';
      default: return 'Movies & TV';
    }
  }

  async testSubtitles(settings: SubtitleSettings, provider: SubtitleProviderName) {
    this.testingSubtitles.update(s => new Set(s).add(provider));
    const show = (result: { success: boolean; message: string }) => this.subtitleTests.update(t => ({ ...t, [provider]: result }));
    try {
      const results = await this.api.testSubtitleProviders(settings, provider);
      const r = results.find(x => x.name === provider);
      show(r ? { success: r.success, message: r.message } : { success: false, message: 'Unknown provider' });
    } catch (e) {
      show({ success: false, message: errorMessage(e) });
    } finally {
      this.testingSubtitles.update(s => { const next = new Set(s); next.delete(provider); return next; });
    }
  }

  async testAllSubtitles(settings: SubtitleSettings) {
    const ready = this.subtitleProviders().filter(p => this.isProviderReady(settings, p));
    await Promise.all(ready.map(p => this.testSubtitles(settings, p.name)));
  }

  protected qualitiesFor(p: QualityProfile) {
    return this.qualities().filter(q => p.allowedQualityIds.includes(q.id)).sort((a, b) => b.weight - a.weight);
  }

  /** Saves every section shown on the current tab (the footer's Save button). */
  async saveTab() {
    if (this.saving()) return;
    this.saving.set(true);
    try {
      switch (this.tab()) {
        case 'media': await this.saveSection('media', this.media()); break;
        case 'downloads': await Promise.all([this.saveSection('downloads', this.downloads()), this.saveSection('automation', this.automation())]); break;
        case 'subtitles':
          await this.saveSection('subtitles', this.subtitles());
          this.subtitleLanguages.load(true).catch(() => { /* The settings are saved; a stale catalogue only affects names until the next load. */ });
          break;
        case 'metadata': await this.saveSection('metadata', this.metadata()); break;
        case 'general': await this.saveSection('general', this.general()); break;
        case 'telemetry': await this.saveTelemetry(); return;
        default: return;
      }
      this.toasts.success('Settings saved');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
      this.unsaved.check();
    }
  }

  private async saveSection<K extends 'media' | 'downloads' | 'automation' | 'metadata' | 'subtitles' | 'general'>(section: K, value: SettingsMap[K] | null) {
    if (!value) return;
    const sent = structuredClone(value); // Edits made while the request runs are still unsaved.
    await this.api.saveSettings(section, value);
    this.saved.set(section, sent);
  }

  async saveLanguages() {
    try {
      this.wantedLanguages = (await this.api.saveSettings('languages', { preferred: this.wantedLanguages })).preferred;
      this.saved.set('languages', { preferred: this.wantedLanguages });
      this.unsaved.check();
      await this.languageCatalog.load(true);
      this.toasts.success('Settings saved');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Switching protocol moves an endpoint on the other protocol's default port (4317 gRPC, 4318 HTTP) along with it. */
  protected setProtocol(t: TelemetrySettings, protocol: OtlpProtocol) {
    const [from, to] = protocol === 'Grpc' ? [':4318', ':4317'] : [':4317', ':4318'];
    if (t.endpoint?.endsWith(from)) t.endpoint = t.endpoint.slice(0, -from.length) + to;
    t.protocol = protocol;
  }

  private async saveTelemetry() {
    const settings = this.telemetry();
    if (!settings) return;
    const saved = await this.api.saveSettings('telemetry', settings);
    this.telemetry.set(saved);
    this.saved.set('telemetry', saved);
    this.unsaved.check();
    this.toasts.success('Settings saved');
    await new Promise(resolve => setTimeout(resolve, this.telemetryStatusDelayMs));
    this.telemetryStatus.set(await this.api.telemetryStatus());
  }

  async testClient(settings: DownloadClientSettings) {
    this.testingClient.set(true);
    try { this.clientTest.set(await this.api.testDownloadClient(settings)); }
    catch (e) { this.clientTest.set({ success: false, message: errorMessage(e) }); }
    finally { this.testingClient.set(false); }
  }

  // Profiles
  editProfile(p: QualityProfile | null) {
    this.profileForm.set(p ? structuredClone(p) : {
      id: 0, name: '', allowedQualityIds: [], cutoffQualityId: 0, upgradeAllowed: true, minSizeMb: 0, maxSizeMb: 0,
      formatScores: [], minFormatScore: 0, cutoffFormatScore: 0,
    });
  }

  protected formatScore(p: QualityProfile, formatId: number) {
    return p.formatScores?.find(s => s.formatId === formatId)?.score ?? 0;
  }

  setFormatScore(p: QualityProfile, formatId: number, score: number | null) {
    const others = (p.formatScores ?? []).filter(s => s.formatId !== formatId);
    p.formatScores = score ? [...others, { formatId, score: Math.trunc(score) }] : others;
  }

  toggleQuality(p: QualityProfile, id: number) {
    p.allowedQualityIds = p.allowedQualityIds.includes(id) ? p.allowedQualityIds.filter(x => x !== id) : [...p.allowedQualityIds, id];
    if (!p.allowedQualityIds.includes(p.cutoffQualityId)) p.cutoffQualityId = this.qualitiesFor(p)[0]?.id ?? 0;
    this.profileForm.set({ ...p });
  }

  async saveProfile(p: QualityProfile) {
    try {
      await this.api.saveQualityProfile(p);
      this.profileForm.set(null);
      this.profiles.set(await this.api.qualityProfiles());
      this.toasts.success('Profile saved');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  async deleteProfile(p: QualityProfile) {
    try {
      await this.api.deleteQualityProfile(p.id);
      this.profileForm.set(null);
      this.profiles.set(await this.api.qualityProfiles());
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  // General
  async regenerate() {
    if (!(await this.dialogs.confirm('Regenerate the API key? Existing integrations will stop working.', { okLabel: 'Regenerate', danger: true }))) return;
    try {
      const updated = await this.api.regenerateApiKey();
      this.saved.set('general', updated);
      // Only the key changed: an unsaved edit next to it stays.
      this.general.update(g => ({ ...(g ?? updated), apiKey: updated.apiKey }));
      this.unsaved.check();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  copy(text: string) {
    navigator.clipboard?.writeText(text).then(() => this.toasts.success('Copied'), () => {});
  }
}
