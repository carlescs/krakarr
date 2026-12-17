import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Dialogs } from '../../core/dialogs';
import { button, settle, setupTest, text, type } from '../../../testing/test-setup';
import { DialogHost } from './dialog-host';

describe('DialogHost', () => {
  function render() {
    setupTest();
    const fixture = TestBed.createComponent(DialogHost);
    return { dialogs: TestBed.inject(Dialogs), fixture, el: fixture.nativeElement as HTMLElement };
  }

  it('shows a confirmation with its labels and resolves with the button pressed', async () => {
    const { dialogs, fixture, el } = render();
    const answer = dialogs.confirm('Delete the rule?', { title: 'Delete rule', okLabel: 'Delete', danger: true });
    await settle(fixture);
    expect(text(el, 'h2')).toBe('Delete rule');
    expect(text(el, '[data-dialog-message]')).toBe('Delete the rule?');
    expect(button(el, 'Delete').className).toContain('btn-danger');

    button(el, 'Cancel').click();
    expect(await answer).toBe(false);
    await settle(fixture);
    expect(el.querySelector('kr-modal')).toBeNull();

    const again = dialogs.confirm('Delete the rule?', { okLabel: 'Delete' });
    await settle(fixture);
    button(el, 'Delete').click();
    expect(await again).toBe(true);
  });

  it('closing the dialog cancels it', async () => {
    const { dialogs, fixture, el } = render();
    const answer = dialogs.confirm('Sure?');
    await settle(fixture);
    button(el, 'Close').click();
    expect(await answer).toBe(false);
  });

  it('prompts for text, starting from the given value', async () => {
    const { dialogs, fixture, el } = render();
    const name = dialogs.prompt('Passkey name', { value: 'Phone', okLabel: 'Rename' });
    await settle(fixture);
    const input = el.querySelector<HTMLInputElement>('[data-dialog-input]')!;
    expect(input.value).toBe('Phone');
    expect(document.activeElement).toBe(input);

    type(el, '[data-dialog-input]', 'Work phone');
    button(el, 'Rename').click();
    expect(await name).toBe('Work phone');
  });

  it('shows an alert with a single button', async () => {
    const { dialogs, fixture, el } = render();
    const done = dialogs.alert('Backup restored.');
    await settle(fixture);
    expect(() => button(el, 'Cancel')).toThrow();
    button(el, 'OK').click();
    await expect(done).resolves.toBeUndefined();
  });
});
