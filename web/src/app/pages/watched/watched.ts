import { DatePipe } from '@angular/common';
import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { WatchedMovie, WatchedMovieAction, WatchedMoviePage } from '../../core/models';
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { Poster } from '../../shared/poster/poster';
import { SettingsLink } from '../../shared/settings-link/settings-link';

/**
 * Movies that were watched on a media server, with "delete, keep or remind me later". Requesters answer for the
 * movies they requested; admins and managers for every movie, and confirm or turn down the deletions plain users
 * asked for when the settings require it. The notification bell links here.
 */
@Component({
  selector: 'kr-watched',
  imports: [SettingsLink, DatePipe, RouterLink, Poster],
  templateUrl: './watched.html',
  styleUrl: './watched.scss',
})
export class WatchedPage implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly staff = inject(Auth).isStaff;

  protected readonly page = signal<WatchedMoviePage | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal<number | null>(null);
  protected readonly items = computed(() => this.page()?.results ?? []);
  /** Whether "Delete" only asks staff (plain users, with approval required). */
  protected readonly deleteAsks = computed(() => !this.staff() && !!this.page()?.requireApproval);

  ngOnInit() {
    void this.load();
    this.events.notificationsUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => void this.load());
  }

  async load() {
    try {
      this.page.set(await this.api.watchedMovies());
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  protected deleteLabel(m: WatchedMovie) {
    if (m.status === 'AwaitingApproval') return this.staff() ? 'Approve deletion' : null;
    return this.deleteAsks() ? 'Ask to delete' : 'Delete';
  }

  async answer(m: WatchedMovie, action: WatchedMovieAction) {
    if (action === 'delete' && !this.deleteAsks() && !(await this.dialogs.confirm(`Delete ${m.title} (${m.year}) and its files?`, { okLabel: 'Delete', danger: true }))) return;
    this.busy.set(m.id);
    try {
      const result = await this.api.answerWatchedMovie(m.id, action);
      switch (result.outcome) {
        case 'Deleted': this.toasts.success(`${m.title} deleted`); break;
        case 'AwaitingApproval': this.toasts.success(`Asked an admin to delete ${m.title}`); break;
        case 'Kept': this.toasts.success(`Keeping ${m.title}`); break;
        case 'Snoozed': this.toasts.success(`We'll ask again in ${this.page()?.remindAfterDays ?? ''} days`); break;
      }
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }
}
