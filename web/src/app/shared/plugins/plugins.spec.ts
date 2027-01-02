import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Plugin, PluginList } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { Plugins } from './plugins';

const list = (...plugins: Partial<Plugin>[]): PluginList => ({
  kind: 'subtitles', directory: '/config/plugins/subtitles',
  plugins: plugins.map(p => ({ id: 'podnapisi', state: 'Loaded', version: '1.2.0', error: null, providers: ['Podnapisi'], bundled: false, ...p })),
});
const unloaded = list({ state: 'Unloaded', version: null, providers: [] });

async function render(overrides: Record<string, (...args: never[]) => unknown>) {
  const api = setupTest({ api: mockApi(overrides) });
  const fixture = TestBed.createComponent(Plugins);
  fixture.componentRef.setInput('kind', 'subtitles');
  const changed = vi.fn();
  fixture.componentInstance.changed.subscribe(changed);
  await settle(fixture);
  return { api, fixture, changed, el: fixture.nativeElement as HTMLElement };
}

describe('Plugins', () => {
  it('unloads a plugin and loads it again', async () => {
    const { api, fixture, changed, el } = await render({
      plugins: async () => list({}), unloadPlugin: async () => unloaded, loadPlugin: async () => list({}),
    });
    expect(text(el, '[data-plugin="podnapisi"]')).toMatch(/podnapisi ?Added ?1.2.0 ?Loaded ?Podnapisi/);

    button(el, 'Unload podnapisi').click();
    await settle(fixture);
    expect(api.unloadPlugin).toHaveBeenCalledWith('subtitles', 'podnapisi');
    expect(text(el, '[data-plugin="podnapisi"] .badge:last-child')).toBe('Unloaded');
    expect(changed).toHaveBeenCalledTimes(1);

    button(el, 'Load podnapisi').click();
    await settle(fixture);
    expect(text(el, '[data-plugin="podnapisi"] .badge:last-child')).toBe('Loaded');
    expect(changed).toHaveBeenCalledTimes(2);
  });

  it('tells the bundled plugins from added ones and shortens their name', async () => {
    const { api, el } = await render({
      plugins: async () => list({ id: 'Krakarr.Subtitles.Subdl', providers: ['SubDL'], bundled: true }),
    });
    expect(text(el, '[data-plugin="Krakarr.Subtitles.Subdl"]')).toMatch(/^Subdl ?Included/);
    button(el, 'Unload Subdl').click();
    expect(api.unloadPlugin).toHaveBeenCalledWith('subtitles', 'Krakarr.Subtitles.Subdl');
  });

  it('says where plugins go and scans for them', async () => {
    const { fixture, changed, el } = await render({
      plugins: async () => list(), scanPlugins: async () => list({ state: 'Failed', version: null, providers: [], error: 'It isn\'t a .NET library.' }),
    });
    expect(text(el)).toContain('/config/plugins/subtitles');
    expect(text(el)).toContain('No plugins found.');

    button(el, 'Scan for plugins').click();
    await settle(fixture);
    expect(text(el, '[data-plugin="podnapisi"]')).toContain('It isn\'t a .NET library.');
    expect(text(button(el, 'Load podnapisi'))).toBe('Try again');
    expect(changed).toHaveBeenCalled();
  });

  it('keeps the list when a request fails', async () => {
    const { fixture, changed, el } = await render({
      plugins: async () => list({}), unloadPlugin: async () => { throw new Error('offline'); },
    });
    button(el, 'Unload podnapisi').click();
    await settle(fixture);
    expect(text(el, '[data-plugin="podnapisi"] .badge:last-child')).toBe('Loaded');
    expect(button(el, 'Unload podnapisi').disabled).toBe(false);
    expect(changed).not.toHaveBeenCalled();
  });
});
