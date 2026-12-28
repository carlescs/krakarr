import { Component, DestroyRef, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../core/api';
import { MovieOrganizePreview } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/**
 * Shows how the files and folders of several movies would be renamed to follow the naming settings, and starts the
 * renaming once confirmed. It runs in the background (see the tasks menu).
 */
@Component({
  selector: 'kr-organize-movies',
  imports: [Modal, FormsModule],
  templateUrl: './organize-movies.html',
  styleUrl: './organize-movies.scss',
})
export class OrganizeMoviesDialog implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  /** Loads the ids of the movies to organize. */
  readonly movies = input.required<() => number[] | Promise<number[]>>();

  /** Cancelled, started or failed to load: there is nothing more to show. */
  readonly closed = output<void>();

  private ids: number[] = [];
  protected readonly plan = signal<MovieOrganizePreview | null>(null);
  protected readonly renameFolder = signal(true);
  protected readonly busy = signal(false);
  /** Movies that change with the chosen options. */
  protected readonly affected = computed(() => {
    const plan = this.plan();
    if (!plan) return 0;
    return this.renameFolder() ? plan.movies : plan.files;
  });
  protected readonly items = computed(() => (this.plan()?.items ?? []).filter(i => i.file || this.renameFolder()));
  protected readonly canOrganize = computed(() => !this.busy() && this.affected() > 0);

  private destroyed = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => { this.destroyed = true; });
  }

  async ngOnInit() {
    try {
      this.ids = await this.movies()();
      this.plan.set(this.ids.length === 0
        ? { checked: 0, movies: 0, folders: 0, files: 0, items: [] }
        : await this.api.moviesOrganizePreview(this.ids));
    } catch (e) {
      if (this.destroyed) return;
      this.toasts.error(errorMessage(e));
      this.closed.emit();
    }
  }

  protected async organize() {
    this.busy.set(true);
    try {
      const command = await this.api.organizeMovies(this.ids, this.renameFolder());
      this.toasts.success(`Queued: ${command.name}`);
      if (!this.destroyed) this.closed.emit();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
