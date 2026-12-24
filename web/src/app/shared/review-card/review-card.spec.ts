import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { ReviewCard } from './review-card';

it('ReviewCard shows author, score, date, the text as written and a link to TMDB', async () => {
  setupTest();
  const fixture = TestBed.createComponent(ReviewCard);
  fixture.componentRef.setInput('review', {
    author: 'Ana', rating: 9, createdAt: '2024-03-05T12:00:00Z', content: '<b>Raw</b>', url: 'https://www.themoviedb.org/review/1',
  });
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  expect(text(el)).toContain('Ana');
  expect(text(el)).toContain('9/10');
  expect(text(el)).toContain('Mar 5, 2024');
  expect(text(el)).toContain('<b>Raw</b>');
  expect(el.querySelector('a[href="https://www.themoviedb.org/review/1"]')).not.toBeNull();
  expect(el.querySelector('kr-overview')).toBeNull();
});
