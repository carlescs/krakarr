import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { PluginField } from '../../core/models';
import { button, mockApi, settle, setupTest } from '../../../testing/test-setup';
import { PluginFields } from './plugin-fields';

async function render(fields: PluginField[], values: Record<string, unknown>) {
  setupTest({ api: mockApi({}) });
  const fixture = TestBed.createComponent(PluginFields);
  fixture.componentRef.setInput('fields', fields);
  fixture.componentRef.setInput('values', values);
  fixture.componentRef.setInput('idPrefix', 'x');
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  const type = async (selector: string, value: string, event = 'input') => {
    const control = el.querySelector(selector) as HTMLInputElement;
    control.value = value;
    control.dispatchEvent(new Event(event));
    await settle(fixture);
  };
  return { fixture, el, type };
}

describe('PluginFields', () => {
  it('edits every type of field in place', async () => {
    const values: Record<string, unknown> = {};
    const { fixture, el, type } = await render([
      { key: 'name', label: 'Name', type: 'Text' },
      { key: 'url', label: 'Address', type: 'Url', placeholder: 'http://' },
      { key: 'count', label: 'Count', type: 'Number' },
      { key: 'fast', label: 'Fast', type: 'Switch' },
      { key: 'mode', label: 'Mode', type: 'Choice', options: [{ value: 'a', label: 'First' }, { value: 'b', label: 'Second' }] },
      { key: 'paths', label: 'Paths', type: 'PathMappings' },
    ], values);

    await type('#x-name', 'n');
    await type('#x-url', 'http://a');
    await type('#x-count', '2.5');
    (el.querySelector('#x-fast') as HTMLInputElement).click();
    const mode = el.querySelector('#x-mode') as HTMLSelectElement;
    expect([...mode.options].map(o => o.text)).toEqual(['Choose…', 'First', 'Second']);
    mode.selectedIndex = 2;
    mode.dispatchEvent(new Event('change'));
    button(el, 'Add to Paths').click();
    await settle(fixture);
    await type('[aria-label="Paths: path in Krakarr"]', '/a');
    await type('[aria-label="Paths: path on the other side"]', '/b');
    expect(values).toEqual({ name: 'n', url: 'http://a', count: 2.5, fast: true, mode: 'b', paths: [{ from: '/a', to: '/b' }] });

    button(el, 'Remove mapping 1').click();
    await settle(fixture);
    expect(values['paths']).toEqual([]);
  });

  it('reveals a secret only once it is replaced', async () => {
    const { fixture, el, type } = await render([{ key: 'token', label: 'Token', type: 'Secret' }], { token: '********' });
    expect(el.querySelector('button')).toBeNull();
    await type('#x-token', 'new');
    const input = el.querySelector('#x-token') as HTMLInputElement;
    expect(input.type).toBe('password');
    button(el, 'Show').click();
    await settle(fixture);
    expect(input.type).toBe('text');
  });
});
