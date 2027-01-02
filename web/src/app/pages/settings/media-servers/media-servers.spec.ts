import { Dialogs } from '../../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { MediaServer, MediaServerConnection, PluginField } from '../../../core/models';
import { UnsavedChanges } from '../../../core/unsaved-changes';
import { MediaServerSettings } from './media-servers';

const connection = (settings: Record<string, unknown>, more: Partial<MediaServerConnection> = {}): MediaServerConnection =>
  ({ settings, refreshLibrary: true, pathMappings: [], playStatus: false, defaultAccount: null, ...more });
const field = (key: string, type: PluginField['type'] = 'Text'): PluginField => ({ key, label: key, type });
const SERVERS: MediaServer[] = [
  { name: 'emby', displayName: 'Emby', available: true, fields: [field('url', 'Url'), field('apiKey', 'Secret')], playStatus: true, accounts: true, links: false, connection: null },
  {
    name: 'jellyfin', displayName: 'Jellyfin', available: true, fields: [field('url', 'Url'), field('apiKey', 'Secret')], playStatus: true, accounts: true, links: true,
    connection: connection({ url: 'http://jf:8096', apiKey: '********' }, { playStatus: true, defaultAccount: 'u1' }),
  },
  {
    name: 'plex', displayName: 'Plex', available: true, fields: [field('url', 'Url'), field('token', 'Secret')], playStatus: true, accounts: false, links: false,
    connection: connection({ url: 'http://plex:32400', token: '********' }, { pathMappings: [{ from: '/data/tv', to: '/tv' }] }),
  },
];

async function render(overrides: Record<string, (...args: never[]) => unknown> = {}) {
  const api = setupTest({
    api: mockApi({
      settings: async () => ({}),
      saveSettings: async (_: string, value: unknown) => value,
      mediaServers: async () => structuredClone(SERVERS),
      saveMediaServer: async (name: string, value: MediaServerConnection) => ({ ...SERVERS.find(s => s.name === name)!, connection: structuredClone(value) }),
      removeMediaServer: async () => undefined,
      mediaServerUsers: async () => [{ id: 'u1', name: 'Anna' }, { id: 'u2', name: 'Zoe' }],
      plugins: async () => ({ kind: 'mediaservers', directory: '/config/plugins/mediaservers', plugins: [] }),
      scanPlugins: async () => ({ kind: 'mediaservers', directory: '/config/plugins/mediaservers', plugins: [] }),
      ...overrides,
    }),
  });
  const fixture = TestBed.createComponent(MediaServerSettings);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

const headings = (el: HTMLElement) => [...el.querySelectorAll('section[data-server] h2')].map(h => h.textContent);
const options = (el: HTMLElement, selector: string) => [...el.querySelectorAll<HTMLOptionElement>(`${selector} option`)].map(o => o.textContent?.trim());

describe('MediaServerSettings', () => {
  afterEach(() => vi.restoreAllMocks());

  it('shows only the servers in use, with their path mappings', async () => {
    const { el } = await render();
    expect(headings(el)).toEqual(['Jellyfin', 'Plex']);
    expect(el.querySelector('[data-server="emby"]')).toBeNull();
    expect((el.querySelector('#jellyfin-url') as HTMLInputElement).value).toBe('http://jf:8096');
    expect((el.querySelector('#jellyfin-refresh') as HTMLInputElement).checked).toBe(true);
    expect(el.querySelectorAll('[data-mappings="plex"] [data-mapping]')).toHaveLength(1);
    expect(options(el, '#add-server')).toEqual(['Add a media server…', 'Emby']);
  });

  it('lists the accounts of a server to pick whose play status to show', async () => {
    const { api, el } = await render();
    expect(api.mediaServerUsers).toHaveBeenCalledWith('jellyfin', expect.objectContaining({ settings: { url: 'http://jf:8096', apiKey: '********' } }));
    expect(api.mediaServerUsers).toHaveBeenCalledTimes(1); // Plex has none
    expect(options(el, '#jellyfin-default-account')).toEqual(['Nobody (only linked users see play status)', 'Anna', 'Zoe']);
    expect((el.querySelector('#jellyfin-default-account') as HTMLSelectElement).selectedOptions[0].textContent?.trim()).toBe('Anna');
  });

  it('adds a server from the picker, with a path mapping, and saves the servers in use', async () => {
    const { api, el, fixture } = await render();
    type(el, '#add-server', 'emby');
    await settle(fixture);
    expect(headings(el)).toEqual(['Emby', 'Jellyfin', 'Plex']);
    expect(el.querySelector('#add-server')).toBeNull();

    type(el, '#emby-url', 'http://emby:8096');
    (el.querySelector('[data-mappings="emby"] button') as HTMLButtonElement).click();
    await settle(fixture);
    const [from, to] = [...el.querySelectorAll<HTMLInputElement>('[data-mappings="emby"] [data-mapping] input')];
    from.value = '/data/movies'; from.dispatchEvent(new Event('input'));
    to.value = 'D:\\Movies'; to.dispatchEvent(new Event('input'));
    (el.querySelector('#plex-play-status') as HTMLInputElement).click();
    await settle(fixture);

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveMediaServer).toHaveBeenCalledTimes(2); // Jellyfin wasn't edited
    expect(api.saveMediaServer).toHaveBeenCalledWith('emby', connection({ url: 'http://emby:8096' }, { playStatus: true, pathMappings: [{ from: '/data/movies', to: 'D:\\Movies' }] }));
    expect(api.saveMediaServer).toHaveBeenCalledWith('plex', expect.objectContaining({ playStatus: true, settings: { url: 'http://plex:32400', token: '********' } }));
  });

  it('keeps the edits of a server that is refused', async () => {
    const { el, fixture } = await render({ saveMediaServer: async () => { throw new Error('Plex needs: token'); } });
    type(el, '#plex-url', 'http://other');
    button(el, 'Save').click();
    await settle(fixture);
    expect((el.querySelector('#plex-url') as HTMLInputElement).value).toBe('http://other');
    expect(TestBed.inject(UnsavedChanges).sections().has('media-servers')).toBe(true);
  });

  it('follows the plugins: a server whose plugin is unloaded can only be removed', async () => {
    let servers = structuredClone(SERVERS);
    const { api, el, fixture } = await render({ mediaServers: async () => structuredClone(servers) });
    type(el, '#jellyfin-url', 'http://edited');
    servers = servers.map(s => (s.name === 'plex' ? { ...s, displayName: 'plex', available: false, fields: [], playStatus: false } : s));
    button(el, 'Scan for plugins').click();
    await settle(fixture);
    expect(text(el, '[data-server="plex"]')).toContain("plugin isn't loaded");
    expect(el.querySelector('#plex-url')).toBeNull();
    expect((el.querySelector('#jellyfin-url') as HTMLInputElement).value).toBe('http://edited'); // edits stay

    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Remove plex').click();
    await settle(fixture);
    expect(api.removeMediaServer).toHaveBeenCalledWith('plex');
    expect(headings(el)).toEqual(['Jellyfin']);
    expect(options(el, '#add-server')).toEqual(['Add a media server…', 'Emby']);
  });

  it('saves the watched movies options with the servers', async () => {
    const { api, el, fixture } = await render();
    expect(text(el, '[data-watched-settings] h2')).toBe('Watched movies');
    // Off by default: the other options wait for it.
    expect((el.querySelector('#watched-remind') as HTMLInputElement).disabled).toBe(true);
    (el.querySelector('#watched-enabled') as HTMLInputElement).click();
    await settle(fixture);
    (el.querySelector('#watched-approval') as HTMLInputElement).click();
    type(el, '#watched-remind', '14');
    await settle(fixture);

    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveSettings).toHaveBeenCalledWith('watched', { enabled: true, requireApproval: false, remindAfterDays: 14 });
  });

  it('removes a server after confirmation, clearing its settings', async () => {
    const { api, el, fixture } = await render();
    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValueOnce(false);
    button(el, 'Remove Plex').click();
    await settle(fixture);
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Remove Plex?'), expect.anything());
    expect(headings(el)).toEqual(['Jellyfin', 'Plex']);
    expect(api.removeMediaServer).not.toHaveBeenCalled();

    confirm.mockResolvedValueOnce(true);
    button(el, 'Remove Plex').click();
    await settle(fixture);
    expect(api.removeMediaServer).toHaveBeenCalledWith('plex');
    expect(headings(el)).toEqual(['Jellyfin']);
    expect(options(el, '#add-server')).toEqual(['Add a media server…', 'Emby', 'Plex']);
  });

  it('removes a server that was only just added without saving anything', async () => {
    const { api, el, fixture } = await render();
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    type(el, '#add-server', 'emby');
    await settle(fixture);
    button(el, 'Remove Emby').click();
    await settle(fixture);
    expect(api.removeMediaServer).not.toHaveBeenCalled();
    expect(headings(el)).toEqual(['Jellyfin', 'Plex']);
  });

  it('removes a path mapping', async () => {
    const { el, fixture } = await render();
    button(el, 'Remove mapping').click();
    await settle(fixture);
    expect(el.querySelectorAll('[data-mappings="plex"] [data-mapping]')).toHaveLength(0);
  });

  it('tests each server and shows the result', async () => {
    const { api, el, fixture } = await render({
      testMediaServer: async (name: string) =>
        (name === 'plex' ? { success: true, serverName: 'Den', version: '1.41.2' } : { success: false, message: 'Emby answered HTTP 401' }),
    });
    button(el, 'Test Plex').click();
    await settle(fixture);
    expect(api.testMediaServer).toHaveBeenCalledWith('plex', expect.objectContaining({ refreshLibrary: true }));
    expect(text(el, '[data-result="plex"]')).toBe('Connected to Den 1.41.2');

    type(el, '#add-server', 'emby');
    await settle(fixture);
    button(el, 'Test Emby').click();
    await settle(fixture);
    expect(text(el, '[data-result="emby"]')).toBe('Emby answered HTTP 401');
  });
});
