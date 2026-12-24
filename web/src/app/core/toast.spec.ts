import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Toasts } from './toast';

describe('Toasts', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });
  const messages = (t: Toasts) => t.items().map(x => x.message);

  it('keeps errors until dismissed and lets the rest go', () => {
    const toasts = TestBed.inject(Toasts);
    toasts.success('Saved');
    toasts.error('Broken');
    vi.advanceTimersByTime(60_000);
    expect(messages(toasts)).toEqual(['Broken']);
    toasts.dismiss(toasts.items()[0].id);
    expect(messages(toasts)).toEqual([]);
  });

  it('shows a repeated message once and a few messages at most', () => {
    const toasts = TestBed.inject(Toasts);
    toasts.error('Offline');
    toasts.error('Offline');
    expect(messages(toasts)).toEqual(['Offline']);
    for (let i = 1; i <= 5; i++) toasts.error(`Error ${i}`);
    expect(messages(toasts)).toEqual(['Error 1', 'Error 2', 'Error 3', 'Error 4', 'Error 5']);
  });
});
