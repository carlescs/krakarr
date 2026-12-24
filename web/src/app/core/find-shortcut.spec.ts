import { afterEach, describe, expect, it } from 'vitest';
import { isFindShortcut } from './find-shortcut';

/** Presses a key on `target` and says whether it is the shortcut there. */
function press(init: KeyboardEventInit, target: HTMLElement = document.body): boolean {
  let result = false;
  const listen = (e: KeyboardEvent) => { result = isFindShortcut(e); };
  document.addEventListener('keydown', listen);
  target.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init }));
  document.removeEventListener('keydown', listen);
  return result;
}

function add(html: string): HTMLElement {
  const host = document.createElement('div');
  host.innerHTML = html;
  document.body.append(host);
  return host.firstElementChild as HTMLElement;
}

describe('isFindShortcut', () => {
  afterEach(() => document.body.replaceChildren());

  it('takes / and Ctrl+K or ⌘K, but no other keys', () => {
    expect(press({ key: '/' })).toBe(true);
    expect(press({ key: '/', shiftKey: true })).toBe(true);
    expect(press({ key: 'k', ctrlKey: true })).toBe(true);
    expect(press({ key: 'K', metaKey: true })).toBe(true);
    expect(press({ key: 'k' })).toBe(false);
    expect(press({ key: 'k', ctrlKey: true, shiftKey: true })).toBe(false);
    expect(press({ key: '/', ctrlKey: true })).toBe(false);
  });

  it('leaves / to a field being typed in', () => {
    const input = add('<input>');
    expect(press({ key: '/' }, input)).toBe(false);
    expect(press({ key: 'k', ctrlKey: true }, input)).toBe(true);
  });

  it('does nothing over a dialog', () => {
    add('<div role="dialog"></div>');
    expect(press({ key: '/' })).toBe(false);
    expect(press({ key: 'k', ctrlKey: true })).toBe(false);
  });
});
