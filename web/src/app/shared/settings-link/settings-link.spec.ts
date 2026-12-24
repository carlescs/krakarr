import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { SettingsLink } from './settings-link';

describe('SettingsLink', () => {
  it.each([['Admin', '/settings/downloads', 'Settings → Download client'], ['Manager', undefined, 'Settings → Download client (ask an admin)']] as const)(
    'shows %s the section', async (role, href, label) => {
      setupTest({ role });
      const fixture = TestBed.createComponent(SettingsLink);
      fixture.componentRef.setInput('section', 'downloads');
      await settle(fixture);
      expect(fixture.nativeElement.querySelector('a')?.getAttribute('href')).toBe(href);
      expect(text(fixture.nativeElement)).toBe(label);
    });
});
