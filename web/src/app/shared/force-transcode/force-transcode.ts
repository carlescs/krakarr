import { Component, inject, input, output, signal } from '@angular/core';
import { Api, errorMessage } from '../../core/api';
import { TranscodeScanResult, TranscodeScope } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/**
 * Asked when a re-encode by hand was rejected because no rule's conditions match (the server said `canForce`): shows
 * why, and either cancels or queues the same files again, forced (the first enabled rule to another codec is used).
 */
@Component({
  selector: 'kr-force-transcode',
  imports: [Modal],
  templateUrl: './force-transcode.html',
  styleUrl: './force-transcode.scss',
})
export class ForceTranscodeDialog {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  /** What was rejected ("S01E01", "this movie", "Season 2"…). */
  readonly label = input.required<string>();
  /** The scope that was rejected; forcing queues it again with `force`. */
  readonly scope = input.required<TranscodeScope>();
  /** Why no rule matched. */
  readonly reason = input<string | null>(null);

  readonly closed = output<void>();
  /** The forced queue answered (whether or not it queued anything): the parent reports it and closes the dialog. */
  readonly forced = output<TranscodeScanResult>();

  protected readonly busy = signal(false);

  async force() {
    this.busy.set(true);
    try {
      this.forced.emit(await this.api.queueTranscode({ ...this.scope(), force: true }));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}

/** The toast after queuing files for re-encoding; `name` names a single file's title ("S01E01"). */
export function queuedMessage(result: TranscodeScanResult, name?: string): string {
  if (result.queued === 0) return result.reason ?? 'No file matches a re-encoding rule';
  return name && result.queued === 1 ? `${name} queued for re-encoding` : `${result.queued} file(s) queued for re-encoding`;
}
