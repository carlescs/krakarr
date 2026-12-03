import { describe, expect, it } from 'vitest';
import { movieState } from './movie-state';

describe('movieState', () => {
  it('tells missing movies from ones not released yet', () => {
    expect(movieState({ hasFile: false, monitored: true, isAvailable: true }, null)).toBe('missing');
    expect(movieState({ hasFile: false, monitored: true, isAvailable: false }, null)).toBe('unreleased');
    // Rows from a server that doesn't send availability keep counting as missing.
    expect(movieState({ hasFile: false, monitored: true }, null)).toBe('missing');
  });

  it('puts files, downloads and unmonitored movies before availability', () => {
    expect(movieState({ hasFile: true, monitored: true, isAvailable: false }, null)).toBe('downloaded');
    expect(movieState({ hasFile: false, monitored: true, isAvailable: false }, 40)).toBe('downloading');
    expect(movieState({ hasFile: false, monitored: false, isAvailable: false }, null)).toBe('unmonitored');
  });
});
