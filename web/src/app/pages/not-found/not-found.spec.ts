import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { routes } from '../../app.routes';
import { NotFoundPage } from './not-found';

describe('NotFoundPage', () => {
  it('is what an unknown address opens, inside the shell', async () => {
    const unknown = routes.find(r => r.children)!.children!.at(-1)!;
    setupTest({ providers: [provideRouter([unknown])] });
    await TestBed.inject(Router).navigateByUrl('/nope/nope');
    expect(TestBed.inject(Router).url).toBe('/nope/nope');
    const fixture = TestBed.createComponent(NotFoundPage);
    await settle(fixture);
    expect(text(fixture.nativeElement, 'h1')).toBe('Page not found');
  });
});
