import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Dialogs } from './core/dialogs';
import { Toasts } from './core/toast';
import { settle, setupTest, text } from '../testing/test-setup';
import { App } from './app';

describe('App', () => {
  it('hosts the router outlet, the toasts and the dialogs', async () => {
    setupTest();
    const fixture = TestBed.createComponent(App);
    TestBed.inject(Toasts).success('Saved');
    void TestBed.inject(Dialogs).confirm('Really?');
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('router-outlet')).not.toBeNull();
    expect(text(el, 'kr-toasts')).toContain('Saved');
    expect(text(el, 'kr-dialogs')).toContain('Really?');
  });
});
