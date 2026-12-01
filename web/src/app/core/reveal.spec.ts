import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { REVEAL_MS, revealOn } from './reveal';

describe('revealOn', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('turns true for a moment each time the source changes, but not for its first value', () => {
    const source = signal(0);
    const revealing = TestBed.runInInjectionContext(() => revealOn(source));
    TestBed.tick();
    expect(revealing()).toBe(false);

    source.set(1);
    TestBed.tick();
    expect(revealing()).toBe(true);

    vi.advanceTimersByTime(REVEAL_MS - 100);
    source.set(2); // restarts the window
    TestBed.tick();
    vi.advanceTimersByTime(REVEAL_MS - 100);
    expect(revealing()).toBe(true);

    vi.advanceTimersByTime(100);
    expect(revealing()).toBe(false);
  });
});
