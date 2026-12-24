import { Injectable, signal } from '@angular/core';

export interface Toast { id: number; kind: 'success' | 'error' | 'info'; message: string; }

/** Messages on screen at once; the oldest makes room. */
const MAX_TOASTS = 5;

@Injectable({ providedIn: 'root' })
export class Toasts {
  readonly items = signal<Toast[]>([]);
  private nextId = 1;

  /** Shows a message for `timeout` ms, or until it is dismissed when null. Repeating one that is on screen replaces it. */
  show(message: string, kind: Toast['kind'] = 'info', timeout: number | null = 4000) {
    const toast = { id: this.nextId++, kind, message };
    this.items.update(t => [...t.filter(x => x.kind !== kind || x.message !== message), toast].slice(-MAX_TOASTS));
    if (timeout !== null) setTimeout(() => this.dismiss(toast.id), timeout);
  }
  success(message: string) { this.show(message, 'success'); }
  /** Stays until dismissed, so there is time to read it. */
  error(message: string) { this.show(message, 'error', null); }
  dismiss(id: number) { this.items.update(t => t.filter(x => x.id !== id)); }
}
