import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Api, errorMessage } from '../../core/api';
import { TranscodeMatch, TranscodeScope } from '../../core/models';
import { Toasts } from '../../core/toast';

/**
 * "Re-encode" for one library file (staff): checks the rules when shown and offers the button only when one matches,
 * so a file can be sent to the queue without waiting for the rule's minimum age or the scheduled scan.
 */
@Component({
  selector: 'kr-reencode-file',
  templateUrl: './reencode-file.html',
  styleUrl: './reencode-file.scss',
})
export class ReencodeFile {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  readonly movieFileId = input<number | undefined>();
  readonly episodeFileId = input<number | undefined>();

  /** The rule and encoder that would re-encode the file; null when none applies (or before the check). */
  protected readonly match = signal<TranscodeMatch | null>(null);
  protected readonly queued = signal(false);
  protected readonly busy = signal(false);
  private readonly scope = computed<TranscodeScope | null>(() => {
    const movieFileId = this.movieFileId();
    const episodeFileId = this.episodeFileId();
    if (movieFileId != null) return { movieFileId };
    return episodeFileId != null ? { episodeFileId } : null;
  });

  constructor() {
    // Check again when another file is shown (the episode dialog reuses the component).
    effect(() => {
      const scope = this.scope();
      untracked(() => void this.check(scope));
    });
  }

  private async check(scope: TranscodeScope | null) {
    this.match.set(null);
    this.queued.set(false);
    if (!scope) return;
    try {
      const result = await this.api.previewTranscode(scope);
      if (scope === this.scope()) this.match.set(result.matches[0] ?? null);
    } catch { /* no button: the re-encoding page shows what's wrong */ }
  }

  protected async queue() {
    const scope = this.scope();
    if (!scope) return;
    this.busy.set(true);
    try {
      const result = await this.api.queueTranscode(scope);
      if (result.queued > 0) {
        this.queued.set(true);
        this.toasts.show('Queued for re-encoding');
      } else {
        this.match.set(null);
        this.toasts.show(result.reason ?? 'No re-encoding rule matches this file');
      }
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
