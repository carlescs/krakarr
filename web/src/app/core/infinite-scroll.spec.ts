import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { settle, setupTest } from '../../testing/test-setup';
import { KrScrollEnd } from './infinite-scroll';

@Component({
  imports: [KrScrollEnd],
  template: `<div [krScrollEndKey]="count()" (krScrollEnd)="reached = reached + 1"></div>`,
})
class Host {
  readonly count = signal(1);
  reached = 0;
}

class FakeObserver {
  static last: FakeObserver;
  readonly observed: Element[] = [];
  constructor(readonly callback: (entries: Partial<IntersectionObserverEntry>[]) => void, readonly options: IntersectionObserverInit) {
    FakeObserver.last = this;
  }
  observe(el: Element) { this.observed.push(el); }
  unobserve() { /* restarts on the next observe */ }
  disconnect() { /* nothing to release */ }
  report(isIntersecting: boolean) { this.callback([{ isIntersecting }]); }
}

describe('KrScrollEnd', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('emits when the end comes into view and observes again when items are added', async () => {
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    setupTest();
    const fixture = TestBed.createComponent(Host);
    await settle(fixture);
    const observer = FakeObserver.last;
    expect(observer.options.rootMargin).toBe('600px');
    expect(observer.observed).toHaveLength(1);

    observer.report(false);
    expect(fixture.componentInstance.reached).toBe(0);
    observer.report(true);
    expect(fixture.componentInstance.reached).toBe(1);

    fixture.componentInstance.count.set(2);
    await settle(fixture);
    expect(FakeObserver.last).toBe(observer);
    expect(observer.observed).toHaveLength(2);
  });

  it('counts the end as in view without IntersectionObserver', async () => {
    vi.stubGlobal('IntersectionObserver', undefined);
    setupTest();
    const fixture = TestBed.createComponent(Host);
    await settle(fixture);
    expect(fixture.componentInstance.reached).toBe(1);
  });
});
