import { Component, OnDestroy, OnInit, inject, input, output } from '@angular/core';
import { DialogHistory } from '../../core/dialog-history';

let openModals = 0;

/**
 * Dialog that is centred on larger screens and becomes a bottom sheet on phones,
 * with a scrollable body and the footer actions always in reach. Going back
 * (button or gesture) closes it rather than leaving the page.
 */
@Component({
  selector: 'kr-modal',
  host: { '(document:keydown.escape)': 'closed.emit()' },
  templateUrl: './modal.html',
  styleUrl: './modal.scss',
})
export class Modal implements OnInit, OnDestroy {
  readonly title = input('');
  readonly width = input('max-w-lg');
  readonly closed = output<void>();

  private readonly history = inject(DialogHistory);
  private releaseHistory?: () => void;

  ngOnInit() {
    // Keep the page behind the dialog from scrolling (matters most on touch devices).
    if (openModals++ === 0) document.body.style.overflow = 'hidden';
    this.releaseHistory = this.history.register(() => this.closed.emit());
  }

  ngOnDestroy() {
    if (--openModals === 0) document.body.style.overflow = '';
    this.releaseHistory?.();
  }
}
