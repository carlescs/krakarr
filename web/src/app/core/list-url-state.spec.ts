import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { describe, expect, it } from 'vitest';
import { settle } from '../../testing/test-setup';
import { syncListUrl } from './list-url-state';

@Component({ template: '' })
class List {
  readonly q = signal('');
  constructor() {
    syncListUrl(['q'], p => this.q.set(p.get('q') ?? ''), () => ({ q: this.q() || null }));
  }
}
@Component({ template: '' })
class Title {}

describe('syncListUrl', () => {
  it('reads the filters from the URL, writes them back and follows links to the same page', async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: 'list/:id', component: List }, { path: 'title', component: Title }])] });
    const harness = await RouterTestingHarness.create();
    const router = TestBed.inject(Router);
    const list = await harness.navigateByUrl('/list/1?q=alien&other=1', List);
    expect(list.q()).toBe('alien');

    list.q.set('heat');
    await settle(harness.fixture);
    expect(router.url).toBe('/list/1?q=heat&other=1');

    await harness.navigateByUrl('/list/2', List);
    await settle(harness.fixture);
    expect(list.q()).toBe('');
    expect(router.url).toBe('/list/2');
  });

  it('does not cancel a navigation to another page', async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([
      { path: 'list', component: List },
      { path: 'title', component: Title, canActivate: [() => new Promise<boolean>(resolve => setTimeout(() => resolve(true), 20))] },
    ])] });
    const harness = await RouterTestingHarness.create();
    const list = await harness.navigateByUrl('/list', List);
    const leaving = TestBed.inject(Router).navigateByUrl('/title');
    list.q.set('heat');
    TestBed.tick();
    expect(await leaving).toBe(true);
    expect(TestBed.inject(Router).url).toBe('/title');
  });
});
