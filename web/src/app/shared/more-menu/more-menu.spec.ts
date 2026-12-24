import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { button, settle } from '../../../testing/test-setup';
import { MoreMenu } from './more-menu';

@Component({
  imports: [MoreMenu],
  template: `<kr-more-menu label="Movie actions"><button class="menu-item">Delete</button></kr-more-menu><p id="outside">x</p>`,
})
class Host {}

describe('MoreMenu', () => {
  it('opens on click and closes from an item, outside clicks and Escape', async () => {
    const fixture = TestBed.createComponent(Host);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const toggle = button(el, 'Movie actions');
    const menu = () => el.querySelector('[role="menu"]');
    expect(menu()).toBeNull();

    toggle.click();
    await settle(fixture);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    button(el, 'Delete').click();
    await settle(fixture);
    expect(menu()).toBeNull();

    toggle.click();
    await settle(fixture);
    (el.querySelector('#outside') as HTMLElement).click();
    await settle(fixture);
    expect(menu()).toBeNull();

    toggle.click();
    await settle(fixture);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await settle(fixture);
    expect(menu()).toBeNull();
  });

  it('opens towards the side with more room', async () => {
    const fixture = TestBed.createComponent(Host);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const host = el.querySelector('kr-more-menu') as HTMLElement;
    const toggle = button(el, 'Movie actions');
    const menu = () => el.querySelector('[role="menu"]') as HTMLElement;
    const place = (left: number) =>
      (host.getBoundingClientRect = () => ({ left, right: left + 40, width: 40 }) as DOMRect);

    place(20);
    toggle.click();
    await settle(fixture);
    expect(menu().classList).toContain('left-0');
    expect(menu().classList).not.toContain('right-0');

    toggle.click();
    place(window.innerWidth - 60);
    toggle.click();
    await settle(fixture);
    expect(menu().classList).toContain('right-0');
    expect(menu().classList).not.toContain('left-0');
  });

  it('walks its items with the arrow keys and returns to the button', async () => {
    TestBed.overrideComponent(Host, { set: { template: `<kr-more-menu label="Movie actions"><button>Edit</button><button disabled>Busy</button><a href="#">Delete</a></kr-more-menu>` } });
    const fixture = TestBed.createComponent(Host);
    const el = document.body.appendChild(fixture.nativeElement as HTMLElement);
    await settle(fixture);
    const press = (key: string) => document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }));
    const focused = () => document.activeElement?.textContent?.trim();
    button(el, 'Movie actions').click();
    await settle(fixture);
    expect(focused()).toBe('Edit');
    press('ArrowDown');
    expect(focused()).toBe('Delete');
    press('ArrowDown');
    expect(focused()).toBe('Edit');
    press('End');
    expect(focused()).toBe('Delete');
    press('Escape');
    await settle(fixture);
    expect(el.querySelector('[role="menu"]')).toBeNull();
    expect(document.activeElement).toBe(button(el, 'Movie actions'));
  });
});
