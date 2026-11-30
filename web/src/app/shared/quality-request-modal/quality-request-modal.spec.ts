import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { MediaRequest, QualityProfile } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { QualityRequestModal } from './quality-request-modal';

const profile = (id: number, name: string): QualityProfile => ({
  id, name, allowedQualityIds: [1], cutoffQualityId: 1, upgradeAllowed: true, minSizeMb: 0, maxSizeMb: 0, formatScores: [], minFormatScore: 0, cutoffFormatScore: 0,
});
const profiles: QualityProfile[] = [profile(1, 'HD-1080p'), profile(2, 'Ultra-HD'), profile(3, 'Any')];

describe('QualityRequestModal', () => {
  it('lists only other quality profiles and submits the chosen one', async () => {
    const created: MediaRequest = {
      id: 9, kind: 'Quality', mediaType: 'Movie', tmdbId: 603, libraryId: 4, title: 'The Matrix', year: 1999,
      status: 'Pending', requestedById: 2, requestedAt: '2026-01-01T00:00:00Z', qualityProfileId: 3, qualityProfileName: 'Any',
    };
    const api = setupTest({ role: 'User', api: mockApi({ requestQuality: async () => created }) });
    const fixture = TestBed.createComponent(QualityRequestModal);
    fixture.componentRef.setInput('mediaType', 'Movie');
    fixture.componentRef.setInput('libraryId', 4);
    fixture.componentRef.setInput('title', 'The Matrix');
    fixture.componentRef.setInput('currentProfileId', 1);
    fixture.componentRef.setInput('profiles', profiles);
    await settle(fixture);

    const el = fixture.nativeElement as HTMLElement;
    expect(text(el)).toContain('HD-1080p');
    const options = [...el.querySelectorAll('option')].map(o => o.textContent?.trim());
    expect(options).toEqual(['Ultra-HD', 'Any']);

    const select = el.querySelector<HTMLSelectElement>('#request-quality-profile')!;
    select.value = select.options[1].value;
    select.dispatchEvent(new Event('change'));
    await settle(fixture);

    const requested = vi.fn();
    fixture.componentInstance.requested.subscribe(requested);
    button(el, 'Request').click();
    await settle(fixture);

    expect(api.requestQuality).toHaveBeenCalledWith('Movie', 4, 3);
    expect(requested).toHaveBeenCalledWith(created);
  });
});
