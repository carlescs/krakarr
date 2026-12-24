import { inject } from '@angular/core';
import { Routes, UrlMatchResult, UrlSegment } from '@angular/router';
import { Auth, authGuard, guestGuard, roleGuard } from './core/auth';
import { calendarRouteMatcher } from './core/calendar';
import { Libraries, libraryRoute } from './core/libraries';
import { MediaType } from './core/models';
import { unsavedChangesGuard } from './core/unsaved-changes';
import { Shell } from './layout/shell/shell';

/** Staff land on the dashboard, plain users on the first library. Runs before the guards, so it may have to load the status. */
async function homeRedirect(): Promise<string> {
  // inject() only works before the first await: the injection context ends there.
  const auth = inject(Auth);
  const librariesService = inject(Libraries);
  const status = auth.status() ?? (await auth.refresh().catch(() => null));
  if (status?.role === 'Admin' || status?.role === 'Manager') return 'dashboard';
  const libraries = await librariesService.load().catch(() => []);
  return libraries[0] ? libraryRoute(libraries[0]).slice(1) : 'discover';
}

/** /movies and /series (old links, "back" buttons) open the first library of that type. */
function firstLibrary(mediaType: MediaType) {
  return async () => {
    const libraries = await inject(Libraries).load().catch(() => []);
    const library = libraries.find(l => l.mediaType === mediaType);
    return library ? libraryRoute(library) : '/discover';
  };
}

/**
 * Matches /settings and /settings/<tab> with one route, so switching tabs keeps the same page instance
 * (and its unsaved edits) instead of rebuilding it.
 */
export function settingsRouteMatcher(segments: UrlSegment[]): UrlMatchResult | null {
  if (segments.length === 0 || segments.length > 2 || segments[0].path !== 'settings') return null;
  return { consumed: segments, posParams: segments[1] ? { tab: segments[1] } : {} };
}

/** Matches /transcoding and /transcoding/<tab> with one route, like the settings, so the page stays alive across tabs. */
export function transcodingRouteMatcher(segments: UrlSegment[]): UrlMatchResult | null {
  if (segments.length === 0 || segments.length > 2 || segments[0].path !== 'transcoding') return null;
  return { consumed: segments, posParams: segments[1] ? { tab: segments[1] } : {} };
}

export const routes: Routes = [
  { path: 'login', canActivate: [guestGuard], loadComponent: () => import('./pages/login/login').then(m => m.LoginPage), title: 'Login · Krakarr' },
  {
    path: '',
    component: Shell,
    canActivate: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: homeRedirect },
      { path: 'dashboard', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/dashboard/dashboard').then(m => m.DashboardPage), title: 'Dashboard · Krakarr' },
      { path: 'discover', loadComponent: () => import('./pages/discover/discover').then(m => m.DiscoverPage), title: 'Discover · Krakarr' },
      { path: 'discover/search', loadComponent: () => import('./pages/unified-search/unified-search').then(m => m.UnifiedSearchPage), title: 'Find titles · Krakarr' },
      { path: 'discover/:media/:list', loadComponent: () => import('./pages/discover-list/discover-list').then(m => m.DiscoverListPage), title: 'Discover · Krakarr' },
      // No title here: the page sets the library's name.
      { path: 'library/:libraryId', loadComponent: () => import('./pages/library/library').then(m => m.LibraryPage) },
      { path: 'movies', pathMatch: 'full', redirectTo: firstLibrary('Movie') },
      { path: 'movies/import', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/library-import/library-import').then(m => m.LibraryImportPage), data: { kind: 'movies' }, title: 'Import movies · Krakarr' },
      // The separate movie, series and people searches became tabs of the one search page; keep old links working.
      { path: 'movies/add', pathMatch: 'full', redirectTo: '/discover/search?type=movies' },
      { path: 'movies/tmdb/:tmdbId', loadComponent: () => import('./pages/title-preview/title-preview').then(m => m.TitlePreviewPage), data: { kind: 'movie' }, title: 'Movie · Krakarr' },
      { path: 'movies/collections/:id', loadComponent: () => import('./pages/movies/collection-detail/collection-detail').then(m => m.CollectionDetailPage), title: 'Collection · Krakarr' },
      { path: 'movies/tmdb/:id/reviews', loadComponent: () => import('./pages/reviews/reviews').then(m => m.ReviewsPage), data: { kind: 'movie', source: 'tmdb' }, title: 'Reviews · Krakarr' },
      { path: 'movies/:id/reviews', loadComponent: () => import('./pages/reviews/reviews').then(m => m.ReviewsPage), data: { kind: 'movie', source: 'library' }, title: 'Reviews · Krakarr' },
      { path: 'movies/:id', loadComponent: () => import('./pages/movies/movie-detail/movie-detail').then(m => m.MovieDetailPage), title: 'Movie · Krakarr' },
      { path: 'series', pathMatch: 'full', redirectTo: firstLibrary('Series') },
      { path: 'series/import', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/library-import/library-import').then(m => m.LibraryImportPage), data: { kind: 'series' }, title: 'Import series · Krakarr' },
      { path: 'series/add', pathMatch: 'full', redirectTo: '/discover/search?type=series' },
      { path: 'series/tmdb/:tmdbId', loadComponent: () => import('./pages/title-preview/title-preview').then(m => m.TitlePreviewPage), data: { kind: 'series' }, title: 'Series · Krakarr' },
      { path: 'series/tmdb/:id/reviews', loadComponent: () => import('./pages/reviews/reviews').then(m => m.ReviewsPage), data: { kind: 'series', source: 'tmdb' }, title: 'Reviews · Krakarr' },
      { path: 'series/:id/reviews', loadComponent: () => import('./pages/reviews/reviews').then(m => m.ReviewsPage), data: { kind: 'series', source: 'library' }, title: 'Reviews · Krakarr' },
      { path: 'series/:id', loadComponent: () => import('./pages/series/series-detail/series-detail').then(m => m.SeriesDetailPage), title: 'Series · Krakarr' },
      { path: 'keywords', loadComponent: () => import('./pages/keyword-search/keyword-search').then(m => m.KeywordSearchPage), title: 'Keywords · Krakarr' },
      { path: 'people', pathMatch: 'full', redirectTo: '/discover/search?type=people' },
      { path: 'people/:id', loadComponent: () => import('./pages/person/person').then(m => m.PersonPage), title: 'Person · Krakarr' },
      { path: 'watched', loadComponent: () => import('./pages/watched/watched').then(m => m.WatchedPage), title: 'Watched movies · Krakarr' },
      { path: 'requests', loadComponent: () => import('./pages/requests/requests').then(m => m.RequestsPage), title: 'Requests · Krakarr' },
      { matcher: calendarRouteMatcher, loadComponent: () => import('./pages/calendar/calendar').then(m => m.CalendarPage), title: 'Calendar · Krakarr' },
      { path: 'subtitles', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/subtitles/subtitles').then(m => m.SubtitlesPage), title: 'Subtitles · Krakarr' },
      { path: 'transcoding/jobs/:id', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/transcoding/transcode-job/transcode-job').then(m => m.TranscodeJobPage), title: 'Re-encode · Krakarr' },
      { matcher: transcodingRouteMatcher, canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/transcoding/transcoding').then(m => m.TranscodingPage), title: 'Re-encoding · Krakarr' },
      { path: 'indexers', canActivate: [roleGuard('Admin')], loadComponent: () => import('./pages/indexers/indexers').then(m => m.IndexersPage), title: 'Indexers · Krakarr' },
      { path: 'search', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/search/search').then(m => m.SearchPage), title: 'Search releases · Krakarr' },
      { path: 'downloads', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/downloads/downloads').then(m => m.DownloadsPage), title: 'Downloads · Krakarr' },
      { path: 'wanted', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/wanted/wanted').then(m => m.WantedPage), title: 'Wanted · Krakarr' },
      { path: 'activity', canActivate: [roleGuard('Manager')], loadComponent: () => import('./pages/activity/activity').then(m => m.ActivityPage), title: 'Activity · Krakarr' },
      { path: 'account', loadComponent: () => import('./pages/settings/account/account').then(m => m.AccountSettings), title: 'Account · Krakarr' },
      { matcher: settingsRouteMatcher, canActivate: [roleGuard('Admin')], canDeactivate: [unsavedChangesGuard], loadComponent: () => import('./pages/settings/settings/settings').then(m => m.SettingsPage), title: 'Settings · Krakarr' },
      { path: '**', loadComponent: () => import('./pages/not-found/not-found').then(m => m.NotFoundPage), title: 'Page not found · Krakarr' },
    ],
  },
];
