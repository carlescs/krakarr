import { A11yModule } from '@angular/cdk/a11y';
import { Component, ElementRef, OnDestroy, OnInit, afterNextRender, input, output, viewChild } from '@angular/core';

/** The open dialogs, the one on top last. */
const openModals: Modal[] = [];

/**
 * Dialog that is centred on larger screens and becomes a bottom sheet on phones,
 * with a scrollable body and the footer actions always in reach. It takes the keyboard focus, keeps Tab inside, and
 * gives the focus back to what opened it when it closes.
 */
@Component({
  selector: 'kr-modal',
  imports: [A11yModule],
  host: { '(document:keydown.escape)': 'onEscape()' },
  templateUrl: './modal.html',
  styleUrl: './modal.scss',
})
export class Modal implements OnInit, OnDestroy {
  readonly title = input('');
  readonly width = input('max-w-lg');
  readonly closed = output<void>();
  private readonly dialog = viewChild.required<ElementRef<HTMLElement>>('dialog');
  private opener: HTMLElement | null = null;

  constructor() {
    afterNextRender(() => {
      // The dialog itself rather than its first field, which would open the keyboard on phones. Content that already
      // took the focus (a confirmation's button) keeps it.
      const dialog = this.dialog().nativeElement;
      if (!dialog.contains(document.activeElement)) dialog.focus({ preventScroll: true });
    });
  }

  ngOnInit() {
    this.opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    openModals.push(this);
    // Keep the page behind the dialog from scrolling (matters most on touch devices).
    document.body.style.overflow = 'hidden';
  }

  ngOnDestroy() {
    openModals.splice(openModals.indexOf(this), 1);
    if (openModals.length === 0) document.body.style.overflow = '';
    if (this.opener?.isConnected) this.opener.focus({ preventScroll: true });
  }

  /** Only the dialog on top closes: a confirmation over a form leaves the form open. */
  protected onEscape() {
    if (openModals.at(-1) === this) this.closed.emit();
  }
}
