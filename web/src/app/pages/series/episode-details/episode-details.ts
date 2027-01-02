import { Component, DestroyRef, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { AgoPipe, BytesPipe } from '../../../core/format';
import { MediaServerLinks } from '../../../core/media-server-links';
import { MediaServerButtons } from '../../../shared/media-server-buttons/media-server-buttons';
import { Episode, EpisodeDetails, MediaInfo, PlayState, SubtitleFile, UntrackedFile } from '../../../core/models';
import { Modal } from '../../../shared/modal/modal';
import { MoreMenu } from '../../../shared/more-menu/more-menu';
import { CreditsView } from '../../../shared/credits/credits';
import { ExternalLinks } from '../../../shared/external-links/external-links';
import { Progress } from '../../../shared/progress/progress';
import { SubtitleList } from '../../../shared/subtitle-list/subtitle-list';
import { MediaInfoView } from '../../../shared/media-info/media-info';
import { PlayStatus } from '../../../shared/play-status/play-status';

/**
 * Dialog with everything about one library episode: what the library stores (file, subtitles, status) plus TMDB's
 * still, score, guest stars, crew and links, fetched when it opens.
 */
@Component({
  selector: 'kr-episode-details',
  imports: [MediaServerButtons, RouterLink, PlayStatus, Modal, MoreMenu, CreditsView, ExternalLinks, Progress, SubtitleList, MediaInfoView, DatePipe, BytesPipe, AgoPipe],
  templateUrl: './episode-details.html',
  styleUrl: './episode-details.scss',
})
export class EpisodeDetailsDialog {
  private readonly api = inject(Api);
  protected readonly auth = inject(Auth);

  readonly seriesId = input.required<number>();
  readonly episode = input.required<Episode>();
  /** Subtitles of the episode's file. */
  readonly subtitles = input<SubtitleFile[]>([]);
  /** Staff: other copies of the episode in the series folder that the library doesn't use (see GET series/{id}/untrackedfiles). */
  readonly otherFiles = input<UntrackedFile[]>([]);
  /** The episode's watched state on the media servers that report it (only watched or part-way watched episodes have one). */
  readonly playStatus = input<PlayState[]>([]);
  /** Plain users: whether a download request is already pending for this episode (or its season). */
  readonly downloadRequested = input(false);
  /** Plain users: whether a download request for this episode is currently being submitted. */
  readonly requestingDownload = input(false);

  readonly closed = output<void>();
  readonly searched = output<void>();
  readonly interactive = output<void>();
  /** Opens the subtitle dialog, searching the given missing language first (or every missing one). */
  readonly manageSubtitles = output<string | null>();
  /** Asks to re-encode the episode's file now (forcing it is offered when no rule matches). */
  readonly reencode = output<void>();
  /** Asks to re-encode the episode's file with options chosen for that run. */
  readonly reencodeCustom = output<void>();
  /** Asks to delete the episode's file. */
  readonly deleteFile = output<void>();
  /** Asks to delete one of `otherFiles` (its path relative to the series folder). */
  readonly deleteOtherFile = output<string>();
  /** A subtitle was deleted from the dialog. */
  readonly subtitlesChanged = output<void>();
  /** Plain users: asks to download this undownloaded episode. */
  readonly requestDownload = output<void>();

  protected readonly details = signal<EpisodeDetails | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  /** Media info of the episode's file (null while loading, when there is no file or it couldn't be read). */
  protected readonly mediaInfo = signal<MediaInfo | null>(null);
  /** The episode's page in the media servers, once it is downloaded and they have scanned it. */
  private readonly serverLinks = new MediaServerLinks();
  protected readonly links = this.serverLinks.found;
  private readonly episodeId = computed(() => this.episode().id);
  private readonly fileId = computed(() => this.episode().episodeFile?.id);

  protected readonly code = computed(() => {
    const e = this.episode();
    return `S${String(e.seasonNumber).padStart(2, '0')}E${String(e.episodeNumber).padStart(2, '0')}`;
  });
  protected readonly title = computed(() => this.episode().title || this.details()?.title || 'TBA');
  protected readonly overview = computed(() => this.episode().overview || this.details()?.overview);
  protected readonly runtime = computed(() => this.episode().runtime || this.details()?.runtime || 0);

  constructor() {
    inject(DestroyRef).onDestroy(() => this.serverLinks.reset());
    // Reload only when another episode is shown, not when the same one is refreshed (download progress).
    effect(() => {
      const seriesId = this.seriesId(), episodeId = this.episodeId();
      untracked(() => { void this.load(seriesId, episodeId); });
    });
    // The file's media info, only when the file changes (a computed id ignores refreshes of the same episode).
    effect(() => {
      const seriesId = this.seriesId(), episodeId = this.episodeId(), fileId = this.fileId();
      untracked(() => {
        void this.loadMediaInfo(seriesId, fileId);
        this.serverLinks.watch(fileId == null ? null : `${seriesId}:${episodeId}:${fileId}`, () => this.api.episodeLinks(seriesId, episodeId));
      });
    });
  }

  private async loadMediaInfo(seriesId: number, fileId: number | undefined) {
    this.mediaInfo.set(null);
    if (fileId == null) return;
    try {
      const info = await this.api.episodeFileMediaInfo(seriesId, fileId);
      if (fileId === this.episode().episodeFile?.id) this.mediaInfo.set(info ?? null);
    } catch {
      // Optional detail: the dialog works without it.
    }
  }

  private async load(seriesId: number, episodeId: number) {
    this.loading.set(true);
    this.error.set(null);
    this.details.set(null);
    try {
      const details = await this.api.episodeDetails(seriesId, episodeId);
      if (episodeId === this.episode().id) this.details.set(details ?? null);
    } catch (e) {
      // A missing TMDB key is reported in Settings; the library's own data is still worth showing.
      const message = errorMessage(e);
      if (episodeId === this.episode().id) this.error.set(message.includes('API key') ? null : message);
    } finally {
      if (episodeId === this.episode().id) this.loading.set(false);
    }
  }
}
