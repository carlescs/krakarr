import { Component, DestroyRef, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { errorMessage } from '../../core/api';
import { OrganizePreview } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/**
 * Shows how the files (and folder) of a movie or series would be renamed to follow the naming settings, and starts the
 * renaming once confirmed.
 */
@Component({
  selector: 'kr-organize-files',
  imports: [Modal, FormsModule],
  templateUrl: './organize-files.html',
  styleUrl: './organize-files.scss',
})
export class OrganizeFilesDialog implements OnInit {
  private readonly toasts = inject(Toasts);

  /** The movie's or series' title. */
  readonly title = input.required<string>();
  /** Label of the checkbox that includes the title's folder. */
  readonly folderLabel = input.required<string>();
  /** Loads what would change. */
  readonly preview = input.required<() => Promise<OrganizePreview>>();
  /** Starts the renaming; resolves once it is queued. */
  readonly action = input.required<(renameFolder: boolean) => Promise<unknown>>();

  /** Cancelled, started or failed to load: there is nothing more to show. */
  readonly closed = output<void>();

  protected readonly plan = signal<OrganizePreview | null>(null);
  protected readonly renameFolder = signal(true);
  protected readonly busy = signal(false);
  protected readonly renameCount = computed(() => this.plan()?.files.filter(f => !f.problem).length ?? 0);
  protected readonly canOrganize = computed(() => !this.busy() && (this.renameCount() > 0 || (!!this.plan()?.newPath && this.renameFolder())));

  /** Navigating to another title removes the dialog while its preview may still be loading. */
  private destroyed = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => { this.destroyed = true; });
  }

  async ngOnInit() {
    try {
      this.plan.set(await this.preview()());
    } catch (e) {
      if (this.destroyed) return;
      this.toasts.error(errorMessage(e));
      this.closed.emit();
    }
  }

  async organize() {
    this.busy.set(true);
    try {
      await this.action()(!!this.plan()?.newPath && this.renameFolder());
      this.toasts.show('Organizing files…');
      if (!this.destroyed) this.closed.emit();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
