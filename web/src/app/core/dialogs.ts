import { Injectable, signal } from '@angular/core';

export interface DialogOptions {
  /** Heading of the dialog; defaults per kind ("Confirm", "Notice"…). */
  title?: string;
  /** Label of the button that accepts ("OK", "Delete"…). */
  okLabel?: string;
  /** Label of the button that dismisses; prompts and confirmations only. */
  cancelLabel?: string;
  /** Styles the accept button as destructive. */
  danger?: boolean;
}

export interface PromptOptions extends DialogOptions {
  /** Starting value of the text field. */
  value?: string;
  placeholder?: string;
}

/** The dialog on screen; `resolve` takes `true`/the text on accept and `false`/`null` on cancel. */
export type OpenDialog =
  | { kind: 'alert'; message: string; options: DialogOptions; resolve: (v: void) => void }
  | { kind: 'confirm'; message: string; options: DialogOptions; resolve: (v: boolean) => void }
  | { kind: 'prompt'; message: string; options: PromptOptions; resolve: (v: string | null) => void };

/**
 * In-app replacements for `window.alert`, `confirm` and `prompt`, shown by `DialogHost` (in the app shell).
 * Each returns a promise; requests made while a dialog is open wait their turn.
 */
@Injectable({ providedIn: 'root' })
export class Dialogs {
  private readonly queue: OpenDialog[] = [];
  readonly current = signal<OpenDialog | null>(null);

  alert(message: string, options: DialogOptions = {}): Promise<void> {
    return new Promise(resolve => this.open({ kind: 'alert', message, options, resolve }));
  }

  /** Resolves `true` when the user accepts, `false` when they cancel or close the dialog. */
  confirm(message: string, options: DialogOptions = {}): Promise<boolean> {
    return new Promise(resolve => this.open({ kind: 'confirm', message, options, resolve }));
  }

  /** Resolves the text entered, or `null` when the user cancels. */
  prompt(message: string, options: PromptOptions = {}): Promise<string | null> {
    return new Promise(resolve => this.open({ kind: 'prompt', message, options, resolve }));
  }

  /** Closes the open dialog: `accept` with the prompt's text (ignored by the other kinds), or cancels. */
  close(accept: boolean, text = '') {
    const d = this.current();
    if (!d) return;
    if (d.kind === 'alert') d.resolve();
    else if (d.kind === 'confirm') d.resolve(accept);
    else d.resolve(accept ? text : null);
    this.current.set(this.queue.shift() ?? null);
  }

  private open(dialog: OpenDialog) {
    if (this.current()) this.queue.push(dialog);
    else this.current.set(dialog);
  }
}
