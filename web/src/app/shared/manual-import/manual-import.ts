import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { BytesPipe } from '../../core/format';
import { Languages } from '../../core/languages';
import { Episode, ManualImportItem, ManualImportOrigin, ManualImportScan, Quality } from '../../core/models';
import { Toasts } from '../../core/toast';
import { FolderBrowser } from '../folder-browser/folder-browser';
import { LanguagePicker } from '../language-picker/language-picker';
import { MediaLink, MediaLinkPicker } from '../media-link-picker/media-link-picker';
import { Modal } from '../modal/modal';

/** One file and what the user says it is. */
export interface ImportRow {
  key: string;
  item: ManualImportItem;
  selected: boolean;
  link: MediaLink | null;
  episodeIds: number[];
  qualityId: number;
  languages: string[];
  releaseGroup: string;
}

/** The episodes of a series that a file's name mentions. */
export function episodesOf(item: ManualImportItem, episodes: readonly Episode[]): Episode[] {
  return episodes.filter(e => item.seasonNumber == null
    ? e.absoluteNumber != null && item.episodeNumbers.includes(e.absoluteNumber)
    : e.seasonNumber === item.seasonNumber && item.episodeNumbers.includes(e.episodeNumber));
}

export function episodeCode(e: { seasonNumber: number; episodeNumber: number }): string {
  return `S${String(e.seasonNumber).padStart(2, '0')}E${String(e.episodeNumber).padStart(2, '0')}`;
}

/**
 * Manual import of a completed download (`downloadId`) or, without one, of a folder on the server: lists the videos with
 * what they seem to be, lets the user correct that, and imports the selected ones.
 */
@Component({
  selector: 'kr-manual-import',
  imports: [BytesPipe, FolderBrowser, LanguagePicker, MediaLinkPicker, Modal],
  templateUrl: './manual-import.html',
  styleUrl: './manual-import.scss',
})
export class ManualImportDialog implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  protected readonly isAdmin = inject(Auth).isAdmin;
  protected readonly catalog = inject(Languages);

  readonly downloadId = input<number>();
  /** The download's name. */
  readonly name = input('');
  readonly closed = output<void>();

  protected readonly folder = signal('');
  protected readonly browsing = signal(false);
  protected readonly loading = signal(false);
  protected readonly error = signal('');
  protected readonly scan = signal<ManualImportScan | null>(null);
  protected readonly rows = signal<ImportRow[]>([]);
  protected readonly qualities = signal<Quality[]>([]);
  /** Key of the row being edited: one at a time, as each editor loads the library's titles. */
  protected readonly editing = signal<string | null>(null);
  protected readonly move = signal(false);
  protected readonly busy = signal(false);
  /** Season chosen in the open editor. */
  private readonly shownSeason = signal<number | null>(null);
  /** Episodes of the series picked so far, by series id. */
  protected readonly episodes = signal(new Map<number, Episode[]>());

  protected readonly selected = computed(() => this.rows().filter(r => r.selected));
  protected readonly allSelected = computed(() => this.rows().length > 0 && this.selected().length === this.rows().length);
  /** Why the selection can't be imported yet; empty when it can. */
  protected readonly problem = computed(() => {
    const rows = this.selected();
    if (rows.length === 0) return 'Select the files to import.';
    const incomplete = rows.find(r => this.missing(r));
    if (incomplete) return `${incomplete.item.name}: ${this.missing(incomplete)}`;
    const targets = rows.flatMap(r => r.link!.kind === 'movie' ? [`m${r.link!.id}`] : r.episodeIds.map(id => `e${id}`));
    return new Set(targets).size < targets.length ? 'Two selected files are the same movie or episode.' : '';
  });

  ngOnInit() {
    void this.catalog.load().catch(() => { /* Codes show instead of names. */ });
    this.api.qualities().then(q => this.qualities.set([...q].sort((a, b) => b.weight - a.weight))).catch(e => this.error.set(errorMessage(e)));
    if (this.downloadId() != null) void this.load();
  }

  private origin(): ManualImportOrigin {
    const downloadId = this.downloadId();
    return downloadId != null ? { downloadId } : { path: this.folder().trim() };
  }

  protected async load() {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set('');
    this.scan.set(null);
    this.rows.set([]);
    this.editing.set(null);
    try {
      const scan = await this.api.manualImportFiles(this.origin());
      this.rows.set(scan.files.map(toRow));
      this.scan.set(scan);
      // Nothing to choose from: open the only file.
      if (scan.files.length === 1 && !this.rows()[0].selected) this.edit(this.rows()[0]);
    } catch (e) {
      this.error.set(errorMessage(e));
    } finally {
      this.loading.set(false);
    }
  }

  protected pickFolder(path: string) {
    this.browsing.set(false);
    this.folder.set(path);
    void this.load();
  }

  /** What the user still has to choose for a row. */
  protected missing(row: ImportRow): string {
    if (!row.link) return 'choose the movie or series';
    return row.link.kind === 'series' && row.episodeIds.length === 0 ? 'choose the episodes' : '';
  }

  /** The server's reasons are about the title it matched: they no longer hold once the user picks another. */
  protected rejections(row: ImportRow): string[] {
    const matched = row.item.movieId ?? row.item.seriesId;
    const kind = row.item.movieId != null ? 'movie' : 'series';
    return row.link && (row.link.id !== matched || row.link.kind !== kind) ? [] : row.item.rejections;
  }

  protected update(key: string, change: Partial<ImportRow>) {
    this.rows.update(rows => rows.map(r => r.key === key ? { ...r, ...change } : r));
  }

  protected toggleAll() {
    const selected = !this.allSelected();
    this.rows.update(rows => rows.map(r => ({ ...r, selected })));
  }

  protected edit(row: ImportRow) {
    this.shownSeason.set(null);
    this.editing.set(this.editing() === row.key ? null : row.key);
    if (row.link?.kind === 'series') void this.loadEpisodes(row.link.id);
  }

  /** Correcting a file means the user wants it; the episodes its name mentions are picked in the new series. */
  protected async setLink(row: ImportRow, link: MediaLink | null) {
    this.update(row.key, { link, episodeIds: [], selected: link !== null });
    if (link?.kind !== 'series') return;
    const episodes = await this.loadEpisodes(link.id);
    this.rows.update(rows => rows.map(r => r.key === row.key && r.link === link && r.episodeIds.length === 0
      ? { ...r, episodeIds: episodesOf(r.item, episodes).map(e => e.id) } : r));
  }

  /** Files without a title whose names say an episode, which probably are of the same series as `row`. */
  protected unmatchedLike(row: ImportRow): ImportRow[] {
    return row.link?.kind === 'series' ? this.rows().filter(r => !r.link && r.item.episodeNumbers.length > 0) : [];
  }

  protected applyToUnmatched(row: ImportRow) {
    for (const other of this.unmatchedLike(row)) void this.setLink(other, row.link);
  }

  private async loadEpisodes(seriesId: number): Promise<Episode[]> {
    const known = this.episodes().get(seriesId);
    if (known) return known;
    try {
      const episodes = await this.api.episodes(seriesId);
      this.episodes.update(m => new Map(m).set(seriesId, episodes));
      return episodes;
    } catch (e) {
      this.toasts.error(errorMessage(e));
      return [];
    }
  }

  protected seasons(row: ImportRow): number[] {
    return [...new Set((this.episodes().get(row.link?.id ?? 0) ?? []).map(e => e.seasonNumber))].sort((a, b) => a - b);
  }

  /** The season shown in the episode list: that of the picked episodes, else what the name says, else the first. */
  protected season(row: ImportRow): number {
    const seasons = this.seasons(row);
    const picked = this.picked(row)[0]?.seasonNumber ?? this.shownSeason() ?? row.item.seasonNumber;
    return picked != null && seasons.includes(picked) ? picked : seasons.find(s => s > 0) ?? seasons[0];
  }

  /** A file holds episodes of one season, so another season starts afresh. */
  protected setSeason(row: ImportRow, season: number) {
    this.shownSeason.set(season);
    this.update(row.key, { episodeIds: [] });
  }

  protected seasonEpisodes(row: ImportRow): Episode[] {
    const season = this.season(row);
    return (this.episodes().get(row.link?.id ?? 0) ?? []).filter(e => e.seasonNumber === season).sort((a, b) => a.episodeNumber - b.episodeNumber);
  }

  private picked(row: ImportRow): Episode[] {
    return (this.episodes().get(row.link?.id ?? 0) ?? []).filter(e => row.episodeIds.includes(e.id));
  }

  protected toggleEpisode(row: ImportRow, id: number) {
    const episodeIds = row.episodeIds.includes(id) ? row.episodeIds.filter(x => x !== id) : [...row.episodeIds, id];
    this.update(row.key, { episodeIds, selected: true });
  }

  protected codes(row: ImportRow): string {
    const loaded = this.episodes().get(row.link?.id ?? 0);
    const known = loaded
      ? loaded.map(e => ({ id: e.id, code: episodeCode(e) }))
      : row.item.episodes;
    return known.filter(e => row.episodeIds.includes(e.id)).map(e => e.code).join(', ');
  }

  protected knownQuality(id: number) { return this.qualities().some(q => q.id === id); }
  protected qualityName(id: number) { return this.qualities().find(q => q.id === id)?.name ?? 'Unknown'; }

  protected readonly code = episodeCode;

  protected async submit() {
    if (this.busy() || this.problem()) return;
    this.busy.set(true);
    try {
      const files = this.selected().map(r => ({
        path: r.item.path,
        archiveEntry: r.item.archiveEntry,
        ...(r.link!.kind === 'movie' ? { movieId: r.link!.id } : { seriesId: r.link!.id, episodeIds: r.episodeIds }),
        qualityId: r.qualityId,
        // Untouched languages stay out, so custom formats go by the release name as usual.
        languages: sameList(r.languages, r.item.languages) ? undefined : r.languages,
        releaseGroup: r.releaseGroup.trim() || undefined,
      }));
      await this.api.manualImport({ ...this.origin(), move: this.downloadId() == null && this.move(), files });
      this.toasts.success(`Importing ${files.length} file${files.length === 1 ? '' : 's'}: follow it in the tasks menu`);
      this.closed.emit();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}

function sameList(a: readonly string[], b: readonly string[]) { return a.length === b.length && a.every((x, i) => x === b[i]); }

function toRow(item: ManualImportItem): ImportRow {
  const id = item.movieId ?? item.seriesId;
  const link: MediaLink | null = id == null ? null
    : { kind: item.movieId != null ? 'movie' : 'series', id, title: item.title ?? '', year: item.year ?? 0 };
  return {
    key: `${item.path}|${item.archiveEntry ?? ''}`, item, link, selected: link !== null && item.rejections.length === 0,
    episodeIds: item.episodes.map(e => e.id), qualityId: item.qualityId, languages: item.languages, releaseGroup: item.releaseGroup ?? '',
  };
}
