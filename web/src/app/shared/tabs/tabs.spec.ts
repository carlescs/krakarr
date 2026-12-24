import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { Tabs } from './tabs';

describe('Tabs', () => {
  it('selects by click and by keyboard, with one tab stop', async () => {
    setupTest();
    const fixture = TestBed.createComponent(Tabs);
    const el = fixture.nativeElement as HTMLElement;
    document.body.append(el);
    fixture.componentRef.setInput('label', 'Lists');
    fixture.componentRef.setInput('tabs', [{ id: 'a', label: 'One' }, { id: 'b', label: 'Two', count: 0 }, { id: 'c', label: 'Three' }]);
    fixture.componentRef.setInput('selected', 'a');
    fixture.componentInstance.selectedChange.subscribe(id => fixture.componentRef.setInput('selected', id));
    await settle(fixture);
    const tabs = [...el.querySelectorAll<HTMLElement>('[role="tab"]')];
    expect(tabs.map(t => text(t))).toEqual(['One', 'Two 0', 'Three']);
    const press = async (key: string) => {
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }));
      await settle(fixture);
      return el.querySelector('[aria-selected="true"]');
    };

    tabs[1].focus();
    tabs[1].click();
    await settle(fixture);
    expect(tabs.map(t => t.tabIndex)).toEqual([-1, 0, -1]);
    expect(await press('ArrowRight')).toBe(tabs[2]);
    expect(document.activeElement).toBe(tabs[2]);
    expect(await press('ArrowRight')).toBe(tabs[0]);
    expect(await press('ArrowLeft')).toBe(tabs[2]);
    expect(await press('Home')).toBe(tabs[0]);
    expect(await press('x')).toBe(tabs[0]);
    el.remove();
  });
});
