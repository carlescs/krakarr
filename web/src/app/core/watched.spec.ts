import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { mockApi, setupTest } from '../../testing/test-setup';
import { WatchedFeature } from './watched';

it('WatchedFeature keeps the last known state when the server does not answer', async () => {
  const api = setupTest({ api: mockApi({ watchedEnabled: async () => ({ enabled: true }) }) });
  const watched = TestBed.inject(WatchedFeature);
  expect(watched.enabled()).toBe(false);
  await watched.refresh();
  expect(watched.enabled()).toBe(true);
  api.watchedEnabled.mockRejectedValue(new Error('offline'));
  await watched.refresh();
  expect(watched.enabled()).toBe(true);
});
