import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { Theme } from '../../../core/theme';
import { button, settle, setupTest } from '../../../../testing/test-setup';
import { AppearanceSettings } from './appearance';

describe('AppearanceSettings', () => {
  afterEach(() => {
    localStorage.clear();
    document.documentElement.classList.remove('light', 'dark');
  });

  it('switches between dark, light and system themes', async () => {
    setupTest({ role: 'User' });
    const fixture = TestBed.createComponent(AppearanceSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const theme = TestBed.inject(Theme);

    expect(button(el, 'System').getAttribute('aria-pressed')).toBe('true');

    button(el, 'Light').click();
    await settle(fixture);
    expect(theme.mode()).toBe('light');
    expect(button(el, 'Light').getAttribute('aria-pressed')).toBe('true');
    expect(document.documentElement.classList.contains('light')).toBe(true);

    button(el, 'Dark').click();
    await settle(fixture);
    expect(theme.mode()).toBe('dark');
    expect(button(el, 'Dark').getAttribute('aria-pressed')).toBe('true');
    expect(document.documentElement.classList.contains('dark')).toBe(true);

    button(el, 'System').click();
    await settle(fixture);
    expect(theme.mode()).toBe('system');
    expect(button(el, 'System').getAttribute('aria-pressed')).toBe('true');
  });
});
