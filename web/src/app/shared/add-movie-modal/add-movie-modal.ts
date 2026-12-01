import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { AVAILABILITY_OPTIONS } from '../../core/calendar';
import { Libraries } from '../../core/libraries';
import { Library, MediaRequest, MinimumAvailability, Movie, MovieLookup, QualityProfile, RootFolder } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/** Library / root folder / profile / monitoring options for adding a TMDB movie, directly or by approving a request. */
@Component({
  selector: 'kr-add-movie-modal',
  imports: [FormsModule, RouterLink, Modal],
  templateUrl: './add-movie-modal.html',
  styleUrl: './add-movie-modal.scss',
})
export class AddMovieModal implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly libraryList = inject(Libraries);

  readonly movie = input.required<Pick<MovieLookup, 'tmdbId' | 'title'>>();
  /** When set, approves this request with the chosen options instead of adding the movie directly. */
  readonly request = input<MediaRequest | null>(null);
  readonly added = output<Movie>();
  readonly approved = output<MediaRequest>();
  readonly closed = output<void>();

  protected readonly adding = signal(false);
  /** Movie libraries; the chosen one decides the root folders offered. */
  protected readonly libraries = signal<Library[]>([]);
  protected readonly libraryId = signal(0);
  private readonly allFolders = signal<RootFolder[]>([]);
  protected readonly rootFolders = computed(() => this.allFolders().filter(f => f.libraryId === this.libraryId()));
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected rootFolder = '';
  protected profileId = 0;
  protected readonly availabilityOptions = AVAILABILITY_OPTIONS;
  protected monitored = true;
  protected searchNow = true;
  protected minimumAvailability: MinimumAvailability = 'Released';

  async ngOnInit() {
    const [folders, profiles] = await Promise.all([this.api.rootFolders(), this.api.qualityProfiles(), this.libraryList.load()]);
    this.allFolders.set(folders.filter(f => f.mediaType === 'Movie'));
    this.profiles.set(profiles);
    this.libraries.set(this.libraryList.movies());
    this.selectLibrary(this.libraryList.preferred('Movie')?.id ?? folders.find(f => f.mediaType === 'Movie')?.libraryId ?? 0);
  }

  /** Picks a library: its first root folder and its default quality profile. */
  protected selectLibrary(id: number) {
    this.libraryId.set(id);
    this.rootFolder = this.rootFolders()[0]?.path ?? '';
    const preferred = this.libraries().find(l => l.id === id)?.defaultQualityProfileId;
    this.profileId = this.profiles().find(p => p.id === preferred)?.id ?? this.profiles()[0]?.id ?? 0;
  }

  async add() {
    this.adding.set(true);
    try {
      const request = this.request();
      if (request) {
        const approved = await this.api.approveRequest(request.id, {
          qualityProfileId: this.profileId, rootFolderPath: this.rootFolder, monitored: this.monitored, searchNow: this.searchNow,
          minimumAvailability: this.minimumAvailability,
        });
        this.toasts.success(`Approved ${approved.title}`);
        this.approved.emit(approved);
        return;
      }
      const created = await this.api.addMovie({
        tmdbId: this.movie().tmdbId, qualityProfileId: this.profileId, rootFolderPath: this.rootFolder,
        monitored: this.monitored, searchForMovie: this.searchNow, minimumAvailability: this.minimumAvailability,
      });
      this.toasts.success(`Added ${created.title}`);
      this.added.emit(created);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.adding.set(false);
    }
  }
}
