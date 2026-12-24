import { TestBed } from '@angular/core/testing';
import { expect, it, vi } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { BackNavigation } from '../../core/back-navigation';
import { BackLink } from './back-link';

it('BackLink goes back on a plain click and leaves new tabs to the browser', async () => {
  setupTest();
  const to = vi.spyOn(TestBed.inject(BackNavigation), 'to').mockImplementation(() => undefined);
  const fixture = TestBed.createComponent(BackLink);
  fixture.componentRef.setInput('to', '/library/1');
  fixture.componentRef.setInput('label', 'Movies');
  await settle(fixture);
  const link = (fixture.nativeElement as HTMLElement).querySelector('a')!;
  expect(text(link)).toBe('Movies');
  expect(link.getAttribute('href')).toBe('/library/1');

  const click = (init: MouseEventInit) => {
    const event = new MouseEvent('click', { bubbles: true, cancelable: true, ...init });
    link.dispatchEvent(event);
    return event.defaultPrevented;
  };
  expect(click({ ctrlKey: true })).toBe(false);
  expect(to).not.toHaveBeenCalled();
  expect(click({})).toBe(true);
  expect(to).toHaveBeenCalledWith('/library/1');
});
