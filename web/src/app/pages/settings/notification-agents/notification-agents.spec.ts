import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { Dialogs } from '../../../core/dialogs';
import { NotificationAgent } from '../../../core/models';
import { NotificationAgents } from './notification-agents';

const phone: NotificationAgent = {
  id: 3, name: 'Phone', type: 'Ntfy', enabled: false, events: ['Failed', 'Imported'],
  settings: { url: 'https://ntfy.sh', token: '********', chatId: null, topic: 'krakarr' },
};

async function open(agents: NotificationAgent[], overrides: Record<string, (...args: never[]) => unknown> = {}) {
  const api = setupTest({ api: mockApi({ notificationAgents: async () => agents, ...overrides }) });
  const fixture = TestBed.createComponent(NotificationAgents);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('NotificationAgents', () => {
  it('lists services with what they are told about', async () => {
    const { el } = await open([phone, { ...phone, id: 4, name: 'Quiet', enabled: true, events: [] }]);
    const parts = (item: string) => [...el.querySelectorAll(`[data-agents] li:${item}-child button span:not(:has(span))`)].map(s => s.textContent?.trim());
    expect(parts('first')).toEqual(['Phone', 'ntfy', 'Off', 'Imported, Download failed']);
    expect(parts('last')).toEqual(['Quiet', 'ntfy', 'No events']);
  });

  it('adds a service, asking for what its type needs', async () => {
    const { api, fixture, el } = await open([], { saveNotificationAgent: async () => phone });
    expect(el.querySelector('[data-empty]')).not.toBeNull();
    button(el, '+ Add service').click();
    await settle(fixture);
    expect(el.querySelector('#agent-url')).toBeNull();
    expect(text(el, 'label[for="agent-token"]')).toBe('Webhook URL');

    type(el, '#agent-token', 'https://discord.com/api/webhooks/1/x');
    await settle(fixture);
    type(el, '#agent-type', 'Telegram');
    await settle(fixture);
    expect(el.querySelector<HTMLInputElement>('#agent-name')!.value).toBe('Telegram');
    expect(el.querySelector<HTMLInputElement>('#agent-token')!.value).toBe('');
    type(el, '#agent-name', 'Family');
    type(el, '#agent-type', 'Ntfy');
    await settle(fixture);
    expect(el.querySelector<HTMLInputElement>('#agent-name')!.value).toBe('Family');
    expect(text(el, 'label[for="agent-token"]')).toBe('Access token (optional)');
    type(el, '#agent-topic', 'krakarr');
    el.querySelector<HTMLInputElement>('[data-event="Grabbed"]')!.click();
    await settle(fixture);
    el.querySelector<HTMLInputElement>('[data-event="Failed"]')!.click();
    await settle(fixture);

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveNotificationAgent).toHaveBeenCalledWith({
      id: 0, name: 'Family', type: 'Ntfy', enabled: true, events: ['Imported', 'Upgraded', 'Grabbed'],
      settings: { url: null, token: null, chatId: null, topic: 'krakarr' },
    });
    expect(el.querySelector('kr-modal')).toBeNull();
  });

  it('sends a test with the values in the form', async () => {
    const { api, fixture, el } = await open([phone], { testNotificationAgent: async () => ({ success: false, message: 'The test failed: timed out' }) });
    button(el, 'Phone').click();
    await settle(fixture);
    type(el, '#agent-topic', 'other');
    button(el, 'Send test').click();
    await settle(fixture);
    expect(api.testNotificationAgent).toHaveBeenCalledWith(expect.objectContaining({ id: 3, settings: expect.objectContaining({ topic: 'other' }) }));
    expect(text(el, '[data-test-result]')).toBe('The test failed: timed out');
  });

  it('keeps the editor open when saving fails', async () => {
    const { fixture, el } = await open([phone], { saveNotificationAgent: async () => { throw new Error('no'); } });
    button(el, 'Phone').click();
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(el.querySelector('kr-modal')).not.toBeNull();
    expect(button(el, 'Save').disabled).toBe(false);
  });

  it('deletes after asking', async () => {
    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValueOnce(false).mockResolvedValueOnce(true);
    const { api, fixture, el } = await open([phone], { deleteNotificationAgent: async () => undefined });
    button(el, 'Phone').click();
    await settle(fixture);
    button(el, 'Delete').click();
    await settle(fixture);
    expect(api.deleteNotificationAgent).not.toHaveBeenCalled();
    button(el, 'Delete').click();
    await settle(fixture);
    expect(api.deleteNotificationAgent).toHaveBeenCalledWith(3);
    expect(el.querySelector('kr-modal')).toBeNull();
    confirm.mockRestore();
  });
});
