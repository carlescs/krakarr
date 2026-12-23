import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';

export type ThemeMode = 'dark' | 'light' | 'system';
export type ResolvedTheme = 'dark' | 'light';

const STORAGE_KEY = 'krakarr.theme';
const THEME_COLORS: Record<ResolvedTheme, string> = { dark: '#090c14', light: '#f1f5f9' };

function loadMode(): ThemeMode {
  try {
    const v = localStorage.getItem(STORAGE_KEY);
    return v === 'dark' || v === 'light' || v === 'system' ? v : 'system';
  } catch {
    return 'system';
  }
}

@Injectable({ providedIn: 'root' })
export class Theme {
  private readonly media = typeof window !== 'undefined' && typeof window.matchMedia === 'function'
    ? window.matchMedia('(prefers-color-scheme: light)')
    : null;
  private readonly systemLight = signal(this.media?.matches ?? false);
  private readonly current = signal<ThemeMode>(loadMode());

  readonly mode = this.current.asReadonly();
  readonly resolved = computed<ResolvedTheme>(() => {
    const mode = this.current();
    if (mode !== 'system') return mode;
    return this.systemLight() ? 'light' : 'dark';
  });

  constructor() {
    const media = this.media;
    if (media) {
      const onChange = (e: MediaQueryListEvent) => {
        this.systemLight.set(e.matches);
        this.apply();
      };
      media.addEventListener('change', onChange);
      inject(DestroyRef).onDestroy(() => media.removeEventListener('change', onChange));
    }
    this.apply();
  }

  set(mode: ThemeMode) {
    this.current.set(mode);
    try { localStorage.setItem(STORAGE_KEY, mode); } catch { /* storage unavailable */ }
    this.apply();
  }

  private apply() {
    if (typeof document === 'undefined') return;
    const resolved = this.resolved();
    const root = document.documentElement;
    root.classList.toggle('light', resolved === 'light');
    root.classList.toggle('dark', resolved === 'dark');
    root.style.colorScheme = resolved;
    document.querySelector('meta[name="color-scheme"]')?.setAttribute('content', resolved);
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', THEME_COLORS[resolved]);
  }
}
