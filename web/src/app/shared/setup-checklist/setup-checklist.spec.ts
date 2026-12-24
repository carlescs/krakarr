import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { mockApi, settle, setupTest } from '../../../testing/test-setup';
import { SetupChecklist } from './setup-checklist';

async function render(mediaType: 'Movie' | 'Series' | null, metadata: object, fail = false) {
  setupTest({
    api: mockApi({
      rootFolders: async () => [{ id: 1, path: '/movies', mediaType: 'Movie' }],
      settings: async () => metadata,
      indexers: async () => { if (fail) throw new Error('down'); return []; },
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
    const { hrefs, done } = await render('Movie', { seriesSource: 'Tvdb', tmdbApiKey: 'x' });
    expect(hrefs).toEqual(['/settings/libraries', '/settings/metadata', '/indexers', '/discover/search?type=movies']);
    expect(done).toEqual(['folder', 'metadata']);
  });

  it('checks the folder and the metadata source of the library kind', async () => {
    expect((await render('Series', { seriesSource: 'Tvdb', tmdbApiKey: 'x' })).done).toEqual([]);
  });

  it('keeps the links when the state cannot be read', async () => {
    const { hrefs, done } = await render(null, {}, true);
    expect(hrefs.at(-1)).toBe('/discover/search');
    expect(done).toEqual([]);
  });
});
