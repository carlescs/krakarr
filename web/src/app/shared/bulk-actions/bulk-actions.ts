import { Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Libraries } from '../../core/libraries';
import { Library } from '../../core/library';
import { BulkResult, MediaType, QualityProfile } from '../../core/models';
import { SelectionModel } from '../../core/selection';
import { Subscriptions } from '../../core/subscriptions';
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';
import { MoreMenu } from '../more-menu/more-menu';
import { OrganizeMoviesDialog } from '../organize-movies/organize-movies';

/** Searches above this many titles ask first: each one is a separate indexer search. */
const CONFIRM_SEARCH_ABOVE = 25;

/**
 * Toolbar for a multi-selection of library titles: every user follows and unfollows; staff also change monitoring,
 * quality profile and library, search, refresh, organize (movies) and delete.
 */
@Component({
  selector: 'kr-bulk-actions',
  imports: [FormsModule, Modal, MoreMenu, OrganizeMoviesDialog],
  templateUrl: './bulk-actions.html',
  styleUrl: './bulk-actions.scss',
})
export class BulkActions {
  readonly mediaType = input.required<MediaType>();
  readonly selection = input.required<SelectionModel>();
  /** Total titles that "Select all" would select. */
  readonly total = input(0);
  /** Shows a "Done" button that emits `closed` (grid selection mode). */
  readonly closable = input(false);
  readonly closed = output<void>();

  protected readonly auth = inject(Auth);
  private readonly api = inject(Api);
  private readonly library = inject(Library);
  private readonly libraries = inject(Libraries);
  private readonly subscriptions = inject(Subscriptions);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);

  protected readonly busy = signal(false);
  protected readonly confirmDelete = signal(false);
  protected deleteFiles = false;
  protected readonly profiles = signal<QualityProfile[] | null>(null);
  protected readonly editingProfile = signal(false);
  protected profileId: number | null = null;
  /** Libraries of this media type that titles can move to (the menu item shows when there are several). */
  protected readonly targetLibraries = computed(() => (this.mediaType() === 'Movie' ? this.libraries.movies() : this.libraries.series()));
  protected readonly movingLibrary = signal(false);
  protected libraryId: number | null = null;

  protected readonly organizing = signal(false);
  protected readonly selectedIds = () => this.selection().selected();

  protected readonly count = computed(() => this.selection().count());

  protected noun(n: number) {
    if (this.mediaType() !== 'Movie') return 'series';
    return n === 1 ? 'movie' : 'movies';
  }

  protected follow(subscribed: boolean) {
    return this.run(async ids => {
      const changed = await this.subscriptions.setMany(this.mediaType(), ids, subscribed);
      this.toasts.success(subscribed ? `Following ${changed} more ${this.noun(changed)}` : `Unfollowed ${changed} ${this.noun(changed)}`);
    });
  }

  protected monitor(monitored: boolean) {
    return this.run(async ids => {
      const result = await this.api.bulkEdit(this.mediaType(), ids, { monitored });
      this.toasts.success(`${monitored ? 'Monitoring' : 'Stopped monitoring'} ${result.affected} ${this.noun(result.affected)}`);
      await this.reload();
    });
  }

  protected async search() {
    const n = this.count();
    if (n > CONFIRM_SEARCH_ABOVE && !(await this.dialogs.confirm(`Search indexers for ${n} ${this.noun(n)}? Each one is a separate search.`, { okLabel: 'Search' }))) return;
    return this.run(async ids => {
      const command = await this.api.bulkSearch(this.mediaType(), ids);
      this.toasts.success(`Queued: ${command.name}`);
    });
  }

  protected refresh() {
    return this.run(async ids => {
      const command = await this.api.bulkRefresh(this.mediaType(), ids);
      this.toasts.success(`Queued: ${command.name}`);
    });
  }

  protected async openProfile() {
    this.editingProfile.set(true);
    if (this.profiles()) return;
    try {
      const profiles = await this.api.qualityProfiles();
      this.profiles.set(profiles);
      this.profileId ??= profiles[0]?.id ?? null;
    } catch (e) {
      this.toasts.error(errorMessage(e));
      this.editingProfile.set(false);
    }
  }

  protected saveProfile() {
    const qualityProfileId = this.profileId;
    if (qualityProfileId == null) return;
    return this.run(async ids => {
      const result = await this.api.bulkEdit(this.mediaType(), ids, { qualityProfileId });
      this.editingProfile.set(false);
      this.toasts.success(`Changed the quality profile of ${result.affected} ${this.noun(result.affected)}`);
      await this.reload();
    });
  }

  protected openLibrary() {
    this.libraryId ??= this.targetLibraries()[0]?.id ?? null;
    this.movingLibrary.set(true);
  }

  protected saveLibrary() {
    const libraryId = this.libraryId;
    const target = this.targetLibraries().find(l => l.id === libraryId);
    if (!target) return;
    return this.run(async ids => {
      const result = await this.api.bulkEdit(this.mediaType(), ids, { libraryId: target.id });
      this.movingLibrary.set(false);
      this.toasts.success(`Moved ${result.affected} ${this.noun(result.affected)} to ${target.name}`);
      await this.reload();
    });
  }

  protected delete() {
    return this.run(async ids => {
      const result = await this.api.bulkDelete(this.mediaType(), ids, this.deleteFiles);
      this.confirmDelete.set(false);
      this.deleteFiles = false;
      this.report(`Removed ${result.affected} ${this.noun(result.affected)}`, result);
      await this.reload();
    });
  }

  private report(message: string, result: BulkResult) {
    if (result.errors.length === 0) this.toasts.success(message);
    else this.toasts.error(`${message}; ${result.errors.length} failed: ${result.errors.slice(0, 3).join(' · ')}`);
  }

  private reload() {
    return this.mediaType() === 'Movie' ? this.library.movies.reload() : this.library.series.reload();
  }

  private async run(action: (ids: number[]) => Promise<void>) {
    const ids = this.selection().selected();
    if (ids.length === 0 || this.busy()) return;
    this.busy.set(true);
    try {
      await action(ids);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
