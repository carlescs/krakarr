import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { MetadataSettings, SeriesSource } from '../../../core/models';
import { mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { SeriesSourceForm } from './series-source';

const tmdb: SeriesSource = { name: 'tmdb', displayName: 'TMDB', available: true, fields: [] };
const tvdb: SeriesSource = {
  name: 'tvdb', displayName: 'TheTVDB', hint: 'Needs a key', available: true,
  fields: [{ key: 'apiKey', label: 'API key', type: 'Secret', required: true }],
};

const settings = (overrides: Partial<MetadataSettings> = {}) =>
  ({ seriesSource: 'tmdb', seriesSources: {}, language: 'en-US', ...overrides }) as MetadataSettings;

async function render(value: MetadataSettings, seriesSources: () => Promise<SeriesSource[]> = async () => [tmdb, tvdb]) {
  setupTest({ api: mockApi({ seriesSources }) });
  const fixture = TestBed.createComponent(SeriesSourceForm);
  fixture.componentRef.setInput('settings', value);
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  const select = async (name: string) => {
    const box = el.querySelector('select')!;
    box.value = name;
    box.dispatchEvent(new Event('change'));
    await settle(fixture);
  };
  return { fixture, el, select };
}

describe('SeriesSourceForm', () => {
  it('sets up a source with the fields its plugin asks for', async () => {
    const value = settings();
    const { fixture, el, select } = await render(value);
    expect([...el.querySelectorAll('option')].map(o => o.textContent)).toEqual(['TMDB', 'TheTVDB']);
    expect(el.querySelector('kr-plugin-fields')).toBeNull();

    await select('tvdb');
    expect(text(el)).toContain('Needs a key');
    type(el, '#settings-tvdb-apiKey', 'abc');
    await settle(fixture);
    expect(value).toMatchObject({ seriesSource: 'tvdb', seriesSources: { tvdb: { apiKey: 'abc' } } });

    await select('tmdb');
    expect(value).toMatchObject({ seriesSource: 'tmdb', seriesSources: { tvdb: { apiKey: 'abc' } } }); // kept for when it is selected again
  });

  it('leaves no trace of a source that was only looked at', async () => {
    const value = settings();
    const { select } = await render(value);
    await select('tvdb');
    await select('tmdb');
    expect(value).toEqual(settings());
  });

  it('says so when the plugin of the selected source is not loaded', async () => {
    const gone = { ...tvdb, displayName: 'tvdb', available: false, hint: null, fields: [] };
    const { el } = await render(settings({ seriesSource: 'tvdb', seriesSources: { tvdb: {} } }), async () => [tmdb, gone]);
    expect(text(el, '[data-unavailable]')).toContain("Its plugin isn't loaded");
    expect(el.querySelector('kr-plugin-fields')).toBeNull();
  });

  it('reports that the sources cannot be listed', async () => {
    const { el } = await render(settings(), async () => { throw new Error('no answer'); });
    expect(text(el)).toContain('no answer');
    expect(el.querySelectorAll('option')).toHaveLength(1);
  });
});
