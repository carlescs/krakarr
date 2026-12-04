import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Api } from './api';

describe('Api', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    return { api: TestBed.inject(Api), http: TestBed.inject(HttpTestingController) };
  }

  it('deletes one untracked file with DELETE, its relative path escaped segment by segment in the URL', async () => {
    const { api, http } = setup();
    const done = api.deleteUntrackedFile(7, 'Season 01/Judith & Michael #1.mkv');
    const req = http.expectOne('api/v1/series/7/untrackedfiles/Season%2001/Judith%20%26%20Michael%20%231.mkv');
    expect(req.request.method).toBe('DELETE');
    req.flush(null, { status: 204, statusText: 'No Content' });
    await done;
    http.verify();
  });

  it('deletes several untracked files with one POST', async () => {
    const { api, http } = setup();
    const done = api.deleteUntrackedFiles(7, ['a.mkv', 'Season 01/b.mkv']);
    const req = http.expectOne('api/v1/series/7/untrackedfiles/bulk/delete');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ paths: ['a.mkv', 'Season 01/b.mkv'] });
    req.flush({ affected: 2, errors: [] });
    expect(await done).toEqual({ affected: 2, errors: [] });
    http.verify();
  });
});
