import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { DownloadClient, DownloadClientSettings } from '../../../core/models';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { DownloadClientForm } from './download-client';

const qbittorrent: DownloadClient = {
  name: 'qbittorrent', displayName: 'qBittorrent', hint: 'Use an existing qBittorrent', available: true, seedLimits: true,
  fields: [{ key: 'url', label: 'WebUI URL', type: 'Url', required: true }, { key: 'password', label: 'Password', type: 'Secret' }],
};

const settings = (overrides: Partial<DownloadClientSettings> = {}): DownloadClientSettings => ({
  client: 'embedded', clients: {}, direct: { maxActive: 3, maxDownloadRateKiB: 0 }, listenPort: 1, maxDownloadRateKiB: 0, maxUploadRateKiB: 0,
  maxConnections: 1, seedRatioLimit: 0, seedTimeLimitMinutes: 0, seedLimitAction: 'Remove', enableDht: true, enablePortForwarding: true, ...overrides,
});

async function render(value: DownloadClientSettings, api: Record<string, (...args: never[]) => unknown> = {}) {
  const mock = setupTest({ api: mockApi({ downloadClients: async () => [qbittorrent], plugins: async () => ({ directory: '/p', plugins: [] }), ...api }) });
  const fixture = TestBed.createComponent(DownloadClientForm);
  fixture.componentRef.setInput('settings', value);
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  const select = async (index: number) => {
    el.querySelectorAll<HTMLInputElement>('input[name="client"]')[index].click();
    await settle(fixture);
  };
  return { fixture, el, select, api: mock };
}

describe('DownloadClientForm', () => {
  it('sets up a client with the fields its plugin asks for', async () => {
    const value = settings();
    const { fixture, el, select } = await render(value);
    expect(el.querySelector('#settings-download-directory')).not.toBeNull();
    expect(text(el)).not.toContain('own share limits');

    await select(1);
    expect(el.querySelector('#settings-download-directory')).toBeNull();
    expect(text(el)).toContain("With both limits at 0, qBittorrent's own share limits apply.");
    type(el, '#settings-qbittorrent-url', 'https://qbt.test');
    type(el, '#settings-client-save-path', '/downloads');
    await settle(fixture);
    expect(value).toMatchObject({ client: 'qbittorrent', clients: { qbittorrent: { settings: { url: 'https://qbt.test' }, savePath: '/downloads' } } });

    await select(0);
    expect(value.client).toBe('embedded');
    expect(value.clients['qbittorrent'].savePath).toBe('/downloads'); // kept for when it is selected again
  });

  it('leaves no trace of a client that was only looked at', async () => {
    const value = settings();
    const { select } = await render(value);
    await select(1);
    await select(0);
    expect(value).toEqual(settings());
  });

  it.each([
    ['http://qbittorrent:8080', true],
    ['http://localhost:8080', false],
    ['http://127.0.0.1:8080', false],
    ['https://qbittorrent.example', false],
    ['', false],
  ])('warns that credentials for %s travel unencrypted: %s', async (url, warned) => {
    const { el } = await render(settings({ client: 'qbittorrent', clients: { qbittorrent: { settings: { url } } } }));
    expect(el.querySelector('[data-http-warning]') !== null).toBe(warned);
  });

  it('tests the client as entered, and forgets the result when the settings are put back', async () => {
    const value = settings({ client: 'qbittorrent', clients: { qbittorrent: { settings: { url: 'https://a.test' } } } });
    let answer: () => unknown = () => ({ success: true, version: 'qBittorrent 5', message: '2 torrent(s)' });
    const { fixture, el, api } = await render(value, { testDownloadClient: async () => answer() });
    button(el, 'Test').click();
    await settle(fixture);
    expect(api.testDownloadClient).toHaveBeenCalledWith(value);
    expect(text(el, '[data-test-result]')).toBe('Connected to qBittorrent 5 · 2 torrent(s)');

    answer = () => { throw new Error('boom'); };
    button(el, 'Test').click();
    await settle(fixture);
    expect(text(el, '[data-test-result]')).toContain('boom');

    fixture.componentRef.setInput('settings', structuredClone(value));
    await settle(fixture);
    expect(el.querySelector('[data-test-result]')).toBeNull();
  });

  it('says so when the plugin of the selected client is not loaded', async () => {
    const gone = { ...qbittorrent, displayName: 'qbittorrent', available: false, hint: null, fields: [], seedLimits: false };
    const { el } = await render(settings({ client: 'qbittorrent', clients: { qbittorrent: { settings: {} } } }), { downloadClients: async () => [gone] });
    expect(text(el, '[data-unavailable]')).toContain("Its plugin isn't loaded");
    expect(el.querySelector('#settings-client-save-path')).toBeNull();
  });

  it('reports that the clients cannot be listed', async () => {
    const { el } = await render(settings(), { downloadClients: async () => { throw new Error('no answer'); } });
    expect(text(el)).toContain('no answer');
    expect(el.querySelectorAll('input[name="client"]')).toHaveLength(1);
  });
});
