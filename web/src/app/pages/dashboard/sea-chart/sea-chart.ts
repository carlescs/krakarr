import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, SpeedPipe, formatBytes, formatDuration } from '../../../core/format';
import { DashboardStats, DownloadMediaInfo, MovieListItem, TorrentStatus } from '../../../core/models';
import { Poster } from '../../../shared/poster/poster';

/** A title drawn on the chart. `at` is how far across its waters it has sailed, from 0 to 1. */
export interface Ship { id: number; link: unknown[]; title: string; posterUrl?: string | null; at: number; lines: string[]; needsYou: boolean; }

/** Titles each zone has room for, by the height of the panel in rows. */
const ROOM: Record<number, { wanted: number; downloading: number; importing: number }> = {
  1: { wanted: 0, downloading: 1, importing: 0 },
  2: { wanted: 2, downloading: 3, importing: 1 },
  3: { wanted: 4, downloading: 5, importing: 3 },
};

/** Finished downloading, whether or not it still seeds. */
function arrived(d: TorrentStatus): boolean {
  return d.state === 'Seeding' || d.state === 'Completed' || (d.state === 'Paused' && d.progress >= 100);
}

function downloadLines(d: TorrentStatus): string[] {
  if (d.state === 'Error') return ['Stopped', d.errorMessage || 'The download failed'];
  if (d.state === 'FetchingMetadata') return ['Looking for peers'];
  const left = `${formatBytes(Math.max(0, d.size - d.downloaded))} to go`;
  if (d.state === 'Paused') return [left, 'Paused'];
  if (d.state === 'Queued') return [left, 'Waiting for a slot'];
  return [left, d.etaSeconds == null ? 'Waiting for peers' : `${formatDuration(d.etaSeconds)} left`];
}

/** Its movie or series, or the downloads page for a torrent of neither. */
function linkOf(d: TorrentStatus): unknown[] {
  if (d.movieId) return ['/movies', d.movieId];
  if (d.seriesId) return ['/series', d.seriesId];
  return ['/downloads'];
}

function titleOf(info: DownloadMediaInfo): string {
  return info.episodes ? `${info.title}, ${info.episodes}` : info.title;
}

/**
 * The way into the library, drawn as a nautical chart: titles sail from Wanted through Downloading and Importing until
 * they reach land. Italic is afloat, upright is ashore, and magenta needs the user. Zones stack on narrow panels.
 */
@Component({
  selector: 'kr-sea-chart',
  imports: [RouterLink, Poster, BytesPipe, SpeedPipe],
  templateUrl: './sea-chart.html',
  styleUrl: './sea-chart.scss',
  host: { class: 'block' },
})
export class SeaChart {
  private readonly api = inject(Api);
  private readonly downloads = inject(Events).downloads;

  readonly stats = input.required<DashboardStats>();
  /** Height of the panel in grid rows. */
  readonly rows = input(3);

  private readonly room = computed(() => ROOM[this.rows()] ?? ROOM[3]);
  private readonly media = signal<ReadonlyMap<number, DownloadMediaInfo>>(new Map());
  private readonly missing = signal<MovieListItem[]>([]);

  private readonly sailing = computed(() => this.downloads().filter(d => !arrived(d)));
  private readonly docking = computed(() => this.downloads().filter(d => arrived(d) && !d.imported && (d.movieId || d.seriesId)));

  /** Closest to land first. */
  protected readonly ships = computed(() =>
    [...this.sailing()].sort((a, b) => b.progress - a.progress || a.id - b.id).slice(0, this.room().downloading)
      .map(d => this.ship(d, downloadLines(d), d.state === 'Error')));
  protected readonly landing = computed(() =>
    this.docking().slice(0, this.room().importing)
      .map(d => this.ship(d, [d.importMessage || 'Moving into the library'], !!d.importMessage)));
  protected readonly moreShips = computed(() => this.sailing().length - this.ships().length);
  protected readonly moreLanding = computed(() => this.docking().length - this.landing().length);

  private readonly fetching = computed(() => new Set(this.downloads().filter(d => d.movieId && !d.imported).map(d => d.movieId)));
  /** Missing movies that nothing is being downloaded for. */
  protected readonly wanted = computed(() =>
    this.missing().filter(m => !this.fetching().has(m.id)).slice(0, this.room().wanted));

  protected readonly rate = computed(() => this.downloads().reduce((sum, d) => sum + d.downloadRate, 0));
  /** Time until everything on the way has arrived at the current rate. */
  protected readonly clearIn = computed(() => {
    const rate = this.rate();
    if (rate <= 0) return null;
    return formatDuration(this.sailing().reduce((sum, d) => sum + Math.max(0, d.size - d.downloaded), 0) / rate);
  });

  /** Ids of the downloads with a title; titles are fetched again only when this set changes. */
  private readonly linkedIds = computed(() =>
    this.downloads().filter(d => (d.movieId || d.seriesId) && !(arrived(d) && d.imported)).map(d => d.id).sort((a, b) => a - b).join(','));

  constructor() {
    effect(() => {
      const ids = this.linkedIds();
      if (!ids) return;
      const known = untracked(this.media);
      if (ids.split(',').every(id => known.has(+id))) return;
      this.api.downloadMedia().then(list => this.media.set(new Map(list.map(i => [i.id, i])))).catch(() => { /* Release names show until the next change. */ });
    });
    // The figures reload when something is grabbed or imported, which is when the missing titles change too.
    effect(() => {
      if (this.stats().library.movies.missing === 0) { this.missing.set([]); return; }
      this.api.movies({ filter: 'missing', page: 1, pageSize: 12 }).then(p => this.missing.set(p.items)).catch(() => { /* The figures still show. */ });
    });
  }

  private ship(d: TorrentStatus, lines: string[], needsYou: boolean): Ship {
    const info = this.media().get(d.id);
    const title = info ? titleOf(info) : d.name;
    return { id: d.id, link: needsYou ? ['/downloads'] : linkOf(d), title, posterUrl: info?.posterUrl, at: Math.min(1, Math.max(0, d.progress / 100)), lines, needsYou };
  }
}
