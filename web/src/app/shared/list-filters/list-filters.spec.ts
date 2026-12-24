import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { button, settle, setupTest, text } from '../../../testing/test-setup';
import { ListFilters } from './list-filters';

@Component({
  imports: [ListFilters],
  template: `<kr-list-filters [active]="active()"><ng-template let-close><button data-pick (click)="picked.set(true); close()">Pick</button></ng-template></kr-list-filters>`,
})
class Host {
  readonly active = signal(0);
  readonly picked = signal(false);
}

describe('ListFilters', () => {
  it('opens the controls in a sheet, which a control can close', async () => {
    setupTest();
    const fixture = TestBed.createComponent(Host);
    const el = fixture.nativeElement as HTMLElement;
    await settle(fixture);
    expect(el.querySelectorAll('[data-pick]')).toHaveLength(1);
    expect(text(el, 'button')).toBe('Filters');
    fixture.componentInstance.active.set(2);
    await settle(fixture);
    button(el, 'Filters, 2 active').click();
    await settle(fixture);
    el.querySelector<HTMLElement>('[role="dialog"] [data-pick]')!.click();
    await settle(fixture);
    expect(fixture.componentInstance.picked()).toBe(true);
    expect(el.querySelector('[role="dialog"]')).toBeNull();
  });
});
