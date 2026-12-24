import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { TitleStrategy, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { expect, it } from 'vitest';
import { PageTitle } from './page-title';

@Component({ template: '' })
class Page {}

it("PageTitle starts as the route's title and keeps the page's own name until another page opens", async () => {
  TestBed.configureTestingModule({ providers: [
    provideRouter([{ path: 'movies/:id', component: Page, title: 'Movie · Krakarr' }]),
    { provide: TitleStrategy, useExisting: PageTitle },
  ] });
  const harness = await RouterTestingHarness.create('/movies/1');
  const page = TestBed.inject(PageTitle);
  expect(page.name()).toBe('Movie');
  page.set('Alien');
  expect(TestBed.inject(Title).getTitle()).toBe('Alien · Krakarr');
  await harness.navigateByUrl('/movies/1?tab=2');
  expect(page.name()).toBe('Alien');
  await harness.navigateByUrl('/movies/2');
  expect(TestBed.inject(Title).getTitle()).toBe('Movie · Krakarr');
});
