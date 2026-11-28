import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { button, settle, setupTest, text } from '../../../testing/test-setup';
import { Pager } from './pager';

@Component({
  imports: [Pager],
  template: `<kr-pager [page]="page()" [total]="total()" [pageSize]="10" (pageChange)="page.set($event)" />`,
})
class Host {
  readonly page = signal(1);
  readonly total = signal(25);
}

describe('Pager', () => {
  it('moves between pages within range', async () => {
    setupTest();
    const fixture = TestBed.createComponent(Host);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el)).toContain('Page 1 of 3');
    expect(button(el, 'Previous').disabled).toBe(true);

    button(el, 'Next').click();
    await settle(fixture);
    button(el, 'Next').click();
    await settle(fixture);
    expect(fixture.componentInstance.page()).toBe(3);
    expect(text(el)).toContain('Page 3 of 3');
    expect(button(el, 'Next').disabled).toBe(true);

    button(el, 'Previous').click();
    await settle(fixture);
    expect(fixture.componentInstance.page()).toBe(2);
  });

  it('hides itself when everything fits on one page', async () => {
    setupTest();
    const fixture = TestBed.createComponent(Host);
    fixture.componentInstance.total.set(10);
    await settle(fixture);
    expect((fixture.nativeElement as HTMLElement).querySelector('nav')).toBeNull();
  });
});
