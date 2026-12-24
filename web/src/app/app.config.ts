import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { PreloadAllModules, provideRouter, withComponentInputBinding, withPreloading, withRouterConfig, withViewTransitions } from '@angular/router';
import { routes } from './app.routes';
import { authInterceptor } from './core/auth';
import { onPageTransition } from './core/page-transition';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(
      routes,
      withComponentInputBinding(),
      withPreloading(PreloadAllModules),
      // Staying on a page after pressing Back (unsaved settings) keeps the history as it was.
      withRouterConfig({ canceledNavigationResolution: 'computed' }),
      withViewTransitions({ skipInitialTransition: true, onViewTransitionCreated: onPageTransition }),
    ),
    provideHttpClient(withInterceptors([authInterceptor])),
  ],
};
