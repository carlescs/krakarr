import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { button, settle, setupTest, text } from '../../../testing/test-setup';
import { LoadError } from './load-error';

async function render(error: unknown) {
  setupTest();
  const fixture = TestBed.createComponent(LoadError);
  fixture.componentRef.setInput('what', 'Movie');
  fixture.componentRef.setInput('error', error);
  fixture.componentRef.setInput('backLink', '/movies');
  fixture.componentRef.setInput('backLabel', 'Browse movies');
  await settle(fixture);
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

describe('LoadError', () => {
  it('says that a title does not exist, without offering to retry', async () => {
    const { el } = await render(new HttpErrorResponse({ status: 404 }));
    expect(text(el, 'h1')).toBe('Movie not found');
    expect(el.querySelector('a')?.getAttribute('href')).toBe('/movies');
    expect(el.querySelector('button')).toBeNull();
  });

  it('shows any other error and retries', async () => {
    const { fixture, el } = await render(new HttpErrorResponse({ status: 0 }));
    const retry = vi.fn();
    fixture.componentInstance.retry.subscribe(retry);
    expect(text(el)).toContain('Cannot reach the Krakarr server');
    button(el, 'Try again').click();
    expect(retry).toHaveBeenCalledOnce();
  });
});
