import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Api } from './api';

describe('Api', () => {
  it('deletes untracked files with DELETE, the paths in the query, in batches', async () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const api = TestBed.inject(Api);
    const http = TestBed.inject(HttpTestingController);
    const paths = Array.from({ length: 30 }, (_, i) => `Season 01/Show - S01E${String(i + 1).padStart(2, '0')}.mkv`);

    const done = api.deleteUntrackedFiles(7, paths);
    const first = http.expectOne(r => r.url === 'api/v1/series/7/untrackedfiles');
    expect(first.request.method).toBe('DELETE');
    expect(first.request.params.getAll('path')).toEqual(paths.slice(0, 25));
    first.flush({ affected: 25, errors: [] });
    await Promise.resolve();
    const second = http.expectOne(r => r.url === 'api/v1/series/7/untrackedfiles');
    expect(second.request.params.getAll('path')).toEqual(paths.slice(25));
    second.flush({ affected: 4, errors: ['x: gone'] });

    expect(await done).toEqual({ affected: 29, errors: ['x: gone'] });
    http.verify();
  });
});
