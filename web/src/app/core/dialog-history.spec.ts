import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { PlatformLocation } from '@angular/common';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { button, settle } from '../../testing/test-setup';
import { Modal } from '../shared/modal/modal';

@Component({ template: '' })
class Blank {}

@Component({
  imports: [Modal],
  template: `
    @if (outer()) {
      <kr-modal title="Outer" (closed)="outer.set(false); closedOuter = closedOuter + 1">
        @if (inner()) { <kr-modal title="Inner" (closed)="inner.set(false)">Inner</kr-modal> }
      </kr-modal>
    }`,
})
class Host {
  readonly outer = signal(false);
  readonly inner = signal(false);
  closedOuter = 0;
}

const level = () => (history.state as { krDialog?: number } | null)?.krDialog ?? 0;

/** Goes back one entry and waits for the popstate and the resulting change detection. */
async function back(fixture: { whenStable(): Promise<unknown> }) {
  const popped = new Promise(resolve => window.addEventListener('popstate', resolve, { once: true }));
  history.back();
  await popped;
  await fixture.whenStable();
}

/** Waits until no history step started by the dialogs is still pending. */
async function idle() {
  for (let i = 0; i < 5; i++) await new Promise(resolve => setTimeout(resolve, 10));
}

describe('DialogHistory', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: 'other', component: Blank }, { path: '**', component: Blank }])] });
  });

  afterEach(idle);

  it('closes the topmost dialog on back instead of leaving the page', async () => {
    const fixture = TestBed.createComponent(Host);
    const host = fixture.componentInstance;
    host.outer.set(true);
    await settle(fixture);
    host.inner.set(true);
    await settle(fixture);
    expect(level()).toBe(2);

    await back(fixture);
    expect(host.inner()).toBe(false);
    expect(host.outer()).toBe(true);

    await back(fixture);
    expect(host.outer()).toBe(false);
    expect(host.closedOuter).toBe(1);
    expect(level()).toBe(0);
  });

  it('takes the entry back off the history when the dialog closes another way', async () => {
    const fixture = TestBed.createComponent(Host);
    const host = fixture.componentInstance;
    host.outer.set(true);
    await settle(fixture);
    expect(level()).toBe(1);

    button(fixture.nativeElement as HTMLElement, 'Close').click();
    await settle(fixture);
    await idle();
    expect(host.outer()).toBe(false);
    expect(level()).toBe(0);
    expect(host.closedOuter).toBe(1);
  });

  it('lets a page opened from a dialog replace its entry', async () => {
    // The router writes to the (mock) PlatformLocation in tests, not to window.history.
    const platform = TestBed.inject(PlatformLocation);
    const push = vi.spyOn(platform, 'pushState');
    const replace = vi.spyOn(platform, 'replaceState');
    const fixture = TestBed.createComponent(Host);
    const host = fixture.componentInstance;
    host.outer.set(true);
    await settle(fixture);

    await TestBed.inject(Router).navigateByUrl('/other');
    expect(replace).toHaveBeenCalledWith(expect.anything(), '', '/other');
    expect(push).not.toHaveBeenCalled();

    // Without a dialog open, links push as usual.
    host.outer.set(false);
    await settle(fixture);
    await idle();
    await TestBed.inject(Router).navigateByUrl('/elsewhere');
    expect(push).toHaveBeenCalledWith(expect.anything(), '', '/elsewhere');
  });
});
