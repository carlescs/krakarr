import { Component, DestroyRef, ElementRef, InjectionToken, afterNextRender, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { movieItems, seriesItems } from '../../core/discover';
import { DiscoverItem, KeywordLookup, MovieListItem, PersonLookup, SeriesListItem } from '../../core/models';
import { DiscoverAdd } from '../../shared/discover-add/discover-add';
import { discoverKey, detailRoute, libraryRoute } from '../../shared/media-card/media-card';
import { MediaRow } from '../../shared/media-row/media-row';
import { Poster } from '../../shared/poster/poster';
import { isFindShortcut } from '../../core/find-shortcut';
import { SettingsLink } from '../../shared/settings-link/settings-link';
import { BackLink } from '../../shared/back-link/back-link';
import { Tabs } from '../../shared/tabs/tabs';

export type SearchTab = 'all' | 'movies' | 'series' | 'people' | 'keywords';
const TABS: readonly SearchTab[] = ['all', 'movies', 'series', 'people', 'keywords'];

/** One kind of result: null until searched, then the hits (or why the lookup failed) for `term`. */
interface Section<T> { items: T[]; error: string | null; term: string; }

/** A title of the user's own library that matches. */
export interface LibraryHit { key: string; route: (string | number)[]; title: string; year: number; posterUrl?: string | null; status: string; }

/** How many movies, and how many series, of the library to show. */
const LIBRARY_HITS = 12;

function movieStatus(m: MovieListItem): string {
  if (m.hasFile) return m.quality || 'Downloaded';
  if (!m.monitored) return 'Not monitored';
  return m.isAvailable === false ? 'Not released' : 'Missing';
}

function libraryHits(movies: MovieListItem[], series: SeriesListItem[], term: string): LibraryHit[] {
  const starts = (h: LibraryHit) => h.title.toLowerCase().replace(/^(the|an?) /, '').startsWith(term.toLowerCase().replace(/^(the|an?) /, ''));
  const hits: LibraryHit[] = [
    ...movies.map(m => ({
      key: `movie-${m.id}`, route: ['/movies', m.id], title: m.title, year: m.year, posterUrl: m.posterUrl,
      status: movieStatus(m),
    })),
    ...series.map(s => ({
      key: `series-${s.id}`, route: ['/series', s.id], title: s.title, year: s.year, posterUrl: s.posterUrl,
      status: `${s.episodeFileCount} of ${s.episodeCount} episodes`,
    })),
  ];
  // Titles beginning with the term first; the sort is stable, so the rest keeps the library's order.
  return hits.sort((a, b) => Number(starts(b)) - Number(starts(a)));
}

/** Pause in typing before the search runs by itself. Each search queries TMDB (and TheTVDB) four times. */
export const LIVE_SEARCH_DEBOUNCE_MS = new InjectionToken<number>('LIVE_SEARCH_DEBOUNCE_MS', {
  providedIn: 'root',
  factory: () => 400,
});

/** Shorter terms only search on Enter: one letter matches too much to be worth the lookups. */
const LIVE_SEARCH_MIN_LENGTH = 2;

/** How many people and keywords the "All" tab previews; the tabs list them all. */
const PREVIEW = 12;

/**
 * One search box: the user's library, and everything TMDB (and TheTVDB, for series) knows: movies, series, people and keywords, looked
 * up in parallel. "All" previews each kind; the tabs list one kind in full. The term and tab live in the URL so a
 * search survives going back from a result.
 */
@Component({
  selector: 'kr-unified-search',
  imports: [Tabs, BackLink, SettingsLink, FormsModule, RouterLink, Poster, MediaRow, DiscoverAdd],
  host: { '(document:keydown)': 'onKeydown($event)' },
  templateUrl: './unified-search.html',
  styleUrl: './unified-search.scss',
})
export class UnifiedSearchPage {
  private readonly api = inject(Api);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  protected readonly auth = inject(Auth);

  /** Query parameters, bound by the router. */
  readonly q = input<string>();
  readonly type = input<string>();

  protected readonly key = discoverKey;
  protected readonly detailRoute = detailRoute;
  protected readonly libraryRoute = libraryRoute;
  protected readonly preview = PREVIEW;

  protected term = '';
  private readonly termInput = viewChild<ElementRef<HTMLInputElement>>('termInput');
  protected readonly tab = signal<SearchTab>('all');
  protected readonly searched = signal('');
  protected readonly searching = signal(false);
  /** Matches in the library: from Krakarr itself, so they also show when TMDB can't be asked. */
  protected readonly library = signal<Section<LibraryHit> | null>(null);
  protected readonly movies = signal<Section<DiscoverItem> | null>(null);
  protected readonly series = signal<Section<DiscoverItem> | null>(null);
  protected readonly people = signal<Section<PersonLookup> | null>(null);
  protected readonly keywords = signal<Section<KeywordLookup> | null>(null);

  protected readonly tabs = computed(() => [
    { id: 'all' as const, label: 'All', count: null },
    { id: 'movies' as const, label: 'Movies', count: this.movies()?.items.length ?? null },
    { id: 'series' as const, label: 'Series', count: this.series()?.items.length ?? null },
    { id: 'people' as const, label: 'People', count: this.people()?.items.length ?? null },
    { id: 'keywords' as const, label: 'Keywords', count: this.keywords()?.items.length ?? null },
  ]);

  /** Every lookup came back empty (and none failed). */
  protected readonly nothing = computed(() => {
    const sections = [this.library(), this.movies(), this.series(), this.people(), this.keywords()];
    return sections.every(s => s && s.items.length === 0 && !s.error);
  });

  /** Error worth a settings link: TMDB or TheTVDB not configured or unreachable. */
  protected readonly setupError = computed(() =>
    [this.movies(), this.series(), this.people(), this.keywords()].map(s => s?.error).find(e => e && /TMDB|TheTVDB/.test(e)) ?? null);

  /** The title being added or requested, and the titles requested from this page (plain users). */
  protected readonly adding = signal<DiscoverItem | null>(null);
  protected readonly requested = signal<ReadonlySet<string>>(new Set());

  /** Bumped on every search; responses for an older one are dropped. */
  private generation = 0;
  private readonly debounceMs = inject(LIVE_SEARCH_DEBOUNCE_MS);
  private liveTimer?: ReturnType<typeof setTimeout>;

  constructor() {
    inject(DestroyRef).onDestroy(() => clearTimeout(this.liveTimer));
    // Ready to type, also when the router (e.g. the top bar's search button) brings us here.
    afterNextRender(() => { if (!this.q()) this.termInput()?.nativeElement.focus(); });
    // URL → state: on first load, and on back/forward.
    effect(() => {
      const q = (this.q() ?? '').trim();
      const type = this.type();
      untracked(() => {
        this.tab.set(TABS.includes(type as SearchTab) ? type as SearchTab : 'all');
        if (q && q !== this.searched()) {
          this.term = q;
          this.run(q);
        }
      });
    });
  }

  search() {
    clearTimeout(this.liveTimer);
    const term = this.term.trim();
    if (!term) return;
    this.run(term);
    this.navigate();
  }

  /** Searches as the user types, once they pause. Clearing the box goes back to the start. */
  protected typed(value: string) {
    clearTimeout(this.liveTimer);
    const term = value.trim();
    if (!term) {
      if (this.searched()) this.reset();
      return;
    }
    if (term.length < LIVE_SEARCH_MIN_LENGTH || term === this.searched()) return;
    this.liveTimer = setTimeout(() => {
      void this.run(term);
      // Typing replaces the history entry, so Back leaves the page instead of stepping through every pause.
      this.navigate(true);
    }, this.debounceMs);
  }

  /** The section still shows the results of an earlier term while the new ones load. */
  protected stale(section: Section<unknown> | null): boolean {
    return section != null && section.term !== this.searched();
  }

  /** The find shortcut on its own page: ready to type a new term over the old one. */
  protected onKeydown(event: KeyboardEvent) {
    if (!isFindShortcut(event)) return;
    event.preventDefault();
    const input = this.termInput()?.nativeElement;
    input?.focus();
    input?.select();
  }

  protected setTab(tab: SearchTab) {
    if (tab === this.tab()) return;
    this.tab.set(tab);
    this.navigate();
  }

  protected initials(name: string) {
    return name.split(/\s+/).filter(Boolean).slice(0, 2).map(p => p[0]).join('').toUpperCase();
  }

  protected isRequested(d: DiscoverItem) {
    return this.requested().has(discoverKey(d));
  }

  protected markAdded(d: DiscoverItem) {
    this.adding.set(null);
    const replace = (s: Section<DiscoverItem> | null) => s && { ...s, items: s.items.map(x => discoverKey(x) === discoverKey(d) ? d : x) };
    if (d.kind === 'movie') this.movies.update(replace);
    else this.series.update(replace);
  }

  protected markRequested() {
    const d = this.adding();
    this.adding.set(null);
    if (d) this.requested.update(keys => new Set(keys).add(discoverKey(d)));
  }

  private async run(term: string) {
    const generation = ++this.generation;
    this.searched.set(term);
    this.searching.set(true);
    // Earlier results stay (dimmed) until each lookup answers, so the lists change in place and animate the difference.

    const settle = async <T, R>(lookup: Promise<T[]>, map: (items: T[]) => R[], target: { set(v: Section<R>): void }) => {
      let section: Section<R>;
      try {
        section = { items: map(await lookup), error: null, term };
      } catch (e) {
        section = { items: [], error: errorMessage(e), term };
      }
      if (generation === this.generation) target.set(section);
    };
    await Promise.all([
      settle(this.lookupLibrary(term), x => x, this.library),
      settle(this.api.lookupMovies(term), movieItems, this.movies),
      settle(this.api.lookupSeries(term), seriesItems, this.series),
      settle(this.api.lookupPeople(term), x => x, this.people),
      settle(this.api.lookupKeywords(term), x => x, this.keywords),
    ]);
    if (generation === this.generation) this.searching.set(false);
  }

  private async lookupLibrary(term: string): Promise<LibraryHit[]> {
    const [movies, series] = await Promise.all([
      this.api.movies({ q: term, pageSize: LIBRARY_HITS }), this.api.seriesList({ q: term, pageSize: LIBRARY_HITS }),
    ]);
    return libraryHits(movies.items, series.items, term);
  }

  private reset() {
    this.generation++;
    this.searched.set('');
    this.searching.set(false);
    for (const s of [this.library, this.movies, this.series, this.people, this.keywords]) s.set(null);
    this.navigate(true);
  }

  private navigate(replaceUrl = false) {
    this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { q: this.searched() || null, type: this.tab() === 'all' ? null : this.tab() },
      queryParamsHandling: 'merge',
      replaceUrl,
    });
  }
}
