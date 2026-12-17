import { Component, ElementRef, afterRenderEffect, inject, linkedSignal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Dialogs } from '../../core/dialogs';
import { Modal } from '../modal/modal';

const TITLES = { alert: 'Notice', confirm: 'Confirm', prompt: 'Enter a value' } as const;

/** Shows the alerts, confirmations and prompts requested through `Dialogs`. Lives once in the app shell. */
@Component({
  selector: 'kr-dialogs',
  imports: [Modal, FormsModule],
  templateUrl: './dialog-host.html',
  styleUrl: './dialog-host.scss',
})
export class DialogHost {
  protected readonly dialogs = inject(Dialogs);
  protected readonly titles = TITLES;
  /** The prompt's text, reset to its starting value whenever another dialog opens. */
  protected readonly text = linkedSignal(() => {
    const d = this.dialogs.current();
    return d?.kind === 'prompt' ? d.options.value ?? '' : '';
  });
  private readonly field = viewChild<ElementRef<HTMLInputElement>>('field');
  private readonly ok = viewChild<ElementRef<HTMLButtonElement>>('ok');

  constructor() {
    let shown: unknown = null;
    // Each new dialog starts from its own value and takes the focus, so Enter answers it.
    afterRenderEffect(() => {
      const d = this.dialogs.current();
      if (d === shown) return;
      shown = d;
      if (!d) return;
      const field = this.field()?.nativeElement;
      if (field) { field.focus(); field.select(); }
      else this.ok()?.nativeElement.focus();
    });
  }

  protected accept() { this.dialogs.close(true, this.text()); }
  protected cancel() { this.dialogs.close(false); }
}
