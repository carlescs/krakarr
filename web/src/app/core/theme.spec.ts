import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Theme } from './theme';

function mockMedia(initialLight: boolean) {
  let listener: ((e: MediaQueryListEvent) => void) | undefined;
  const mql = {
    matches: initialLight,
    media: '(prefers-color-scheme: light)',
    addEventListener: vi.fn((_: string, cb: (e: MediaQueryListEvent) => void) => { listener = cb; }),
    removeEventListener: vi.fn(),
  };
  Object.defineProperty(window, 'matchMedia', {
    configurable: true,
    writable: true,
    value: vi.fn().mockReturnValue(mql as unknown as MediaQueryList),
  });
  return {
    mql,
    change(light: boolean) {
      mql.matches = light;
      listener?.({ matches: light } as MediaQueryListEvent);
    },
  };
}

describe('Theme', () => {
  afterEach(() => {
    localStorage.clear();
    document.documentElement.classList.remove('light', 'dark');
    document.documentElement.style.colorScheme = '';
    Reflect.deleteProperty(window, 'matchMedia');
  });

  it('defaults to system mode and follows OS preference changes', () => {
    const media = mockMedia(false);
    const theme = TestBed.inject(Theme);
    expect(theme.mode()).toBe('system');
    expect(theme.resolved()).toBe('dark');
    expect(document.documentElement.classList.contains('dark')).toBe(true);
    expect(document.documentElement.classList.contains('light')).toBe(false);

    media.change(true);
    expect(theme.resolved()).toBe('light');
    expect(document.documentElement.classList.contains('light')).toBe(true);
    expect(document.documentElement.classList.contains('dark')).toBe(false);
  });

  it('persists explicit light and dark selections and restores them', () => {
    mockMedia(false);
    const theme = TestBed.inject(Theme);

    theme.set('light');
    expect(theme.mode()).toBe('light');
    expect(theme.resolved()).toBe('light');
    expect(localStorage.getItem('krakarr.theme')).toBe('light');
    expect(document.documentElement.classList.contains('light')).toBe(true);

    theme.set('dark');
    expect(theme.mode()).toBe('dark');
    expect(theme.resolved()).toBe('dark');
    expect(localStorage.getItem('krakarr.theme')).toBe('dark');
    expect(document.documentElement.classList.contains('dark')).toBe(true);

    TestBed.resetTestingModule();
    localStorage.setItem('krakarr.theme', 'light');
    const restored = TestBed.inject(Theme);
    expect(restored.mode()).toBe('light');
    expect(restored.resolved()).toBe('light');
    expect(document.documentElement.classList.contains('light')).toBe(true);
  });
});
