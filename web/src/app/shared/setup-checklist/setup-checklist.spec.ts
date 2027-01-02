import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { mockApi, settle, setupTest } from '../../../testing/test-setup';
import { SetupChecklist } from './setup-checklist';

async function render(mediaType: 'Movie' | 'Series' | null, metadata: object, api: Record<string, () => unknown> = {}) {
  setupTest({
    api: mockApi({
      rootFolders: async () => [{ id: 1, path: '/movies', mediaType: 'Movie' }],
      settings: async () => metadata,
      indexers: async () => [],
      ...api,
    }),
  });
  const fixture = TestBed.createComponent(SetupChecklist);
  fixture.componentRef.setInput('mediaType', mediaType);
  await settle(fixture);
  const steps = [...(fixture.nativeElement as HTMLElement).querySelectorAll('a')];
  return { hrefs: steps.map(s => s.getAttribute('href')), done: steps.filter(s => s.textContent!.includes('(done)')).map(s => s.dataset['step']) };
}

describe('SetupChecklist', () => {
  it('links to each step and ticks what is set up', async () => {
    const { hrefs, done } = await render('Movie', { seriesSource: 'tvdb', seriesSources: {}, tmdbApiKey: 'x' });
    expect(hrefs).toEqual(['/settings/libraries', '/settings/metadata', '/indexers', '/discover/search?type=movies']);
    expect(done).toEqual(['folder', 'metadata']);
  });

  it.each([
    ['tmdb', {}, true, ['metadata']],
    ['tvdb', {}, true, []],
    ['tvdb', { apiKey: '********' }, true, ['metadata']],
    ['tvdb', { apiKey: '********' }, false, []],
  ])('checks the folder and the metadata source of series: %s %o, loaded: %s', async (seriesSource, values, available, done) => {
    const sources = [{ name: 'tvdb', displayName: 'TheTVDB', available, fields: [{ key: 'apiKey', label: 'API key', type: 'Secret', required: true }, { key: 'pin', label: 'PIN', type: 'Secret' }] }];
    expect((await render('Series', { seriesSource, seriesSources: { tvdb: values }, tmdbApiKey: 'x' }, { metadataProviders: async () => sources })).done).toEqual(done);
  });

  it('keeps the links when the state cannot be read', async () => {
    const { hrefs, done } = await render(null, {}, { indexers: async () => { throw new Error('down'); } });
    expect(hrefs.at(-1)).toBe('/discover/search');
    expect(done).toEqual([]);
  });
});
