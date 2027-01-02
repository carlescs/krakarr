import { HttpErrorResponse, HttpEvent, HttpRequest } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router, UrlTree } from '@angular/router';
import { firstValueFrom, of, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { Api } from './api';
import { Auth, authGuard, authInterceptor, guestGuard, roleGuard } from './auth';
import { mockApi } from '../../testing/test-setup';

describe('Auth', () => {
  it('computes role flags and handles login, setup, logout, and markLoggedOut', async () => {
    const api = mockApi({
      authStatus: async () => ({ setupRequired: false, authenticated: true, username: 'alice', role: 'Manager' }),
      login: async () => undefined,
      setup: async () => undefined,
      logout: async () => undefined,
      unsubscribePush: async () => undefined,
    });
    TestBed.configureTestingModule({ providers: [{ provide: Api, useValue: api }, provideRouter([])] });
    const auth = TestBed.inject(Auth);

    expect(auth.role()).toBe('User');
    expect(auth.isAdmin()).toBe(false);
    expect(auth.isStaff()).toBe(false);

    await auth.login('alice', 'pw');
    expect(auth.role()).toBe('Manager');
    expect(auth.isAdmin()).toBe(false);
    expect(auth.isStaff()).toBe(true);

    await auth.setup('admin', 'pw', 'tok');
    expect(api.setup).toHaveBeenCalledWith('admin', 'pw', 'tok');

    auth.markLoggedOut();
    expect(auth.status()?.authenticated).toBe(false);

    await auth.logout();
    expect(api.logout).toHaveBeenCalled();
    expect(auth.status()?.authenticated).toBe(false);
  });

  it('enforces authGuard, guestGuard, and roleGuard', async () => {
    const api = mockApi({
      authStatus: async () => ({ setupRequired: false, authenticated: false }),
    });
    TestBed.configureTestingModule({ providers: [{ provide: Api, useValue: api }, provideRouter([])] });
    const auth = TestBed.inject(Auth);

    // Unauthenticated -> authGuard redirects to /login, guestGuard allows
    const r1 = await TestBed.runInInjectionContext(() => authGuard({} as never, {} as never));
    expect((r1 as UrlTree).toString()).toBe('/login');
    const g1 = await TestBed.runInInjectionContext(() => guestGuard({} as never, {} as never));
    expect(g1).toBe(true);

    // Authenticated as User -> guestGuard redirects /, roleGuard('Manager') redirects /discover
    auth.status.set({ setupRequired: false, authenticated: true, username: 'bob', role: 'User' });
    expect(await TestBed.runInInjectionContext(() => authGuard({} as never, {} as never))).toBe(true);
    const g2 = await TestBed.runInInjectionContext(() => guestGuard({} as never, {} as never));
    expect((g2 as UrlTree).toString()).toBe('/');
    const rgUser = await TestBed.runInInjectionContext(() => roleGuard('Manager')({} as never, {} as never));
    expect((rgUser as UrlTree).toString()).toBe('/discover');

    // Authenticated as Admin -> roleGuard('Manager') allows
    auth.status.set({ setupRequired: false, authenticated: true, username: 'root', role: 'Admin' });
    expect(await TestBed.runInInjectionContext(() => roleGuard('Manager')({} as never, {} as never))).toBe(true);
  });

  it('redirects to /login on 401 from non-auth endpoints in authInterceptor', async () => {
    TestBed.configureTestingModule({ providers: [{ provide: Api, useValue: mockApi() }, provideRouter([])] });
    const auth = TestBed.inject(Auth);
    const router = TestBed.inject(Router);
    const navSpy = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
    auth.status.set({ setupRequired: false, authenticated: true, username: 'a', role: 'Admin' });

    const ok$ = TestBed.runInInjectionContext(() =>
      authInterceptor(new HttpRequest('GET', '/api/v1/movies'), req => {
        expect(req.headers.get('X-Requested-With')).toBe('krakarr'); // the server refuses changes without it
        return of({} as HttpEvent<unknown>);
      }),
    );
    await firstValueFrom(ok$);

    const err401$ = TestBed.runInInjectionContext(() =>
      authInterceptor(new HttpRequest('GET', '/api/v1/movies'), () =>
        throwError(() => new HttpErrorResponse({ status: 401, url: '/api/v1/movies' })),
      ),
    );
    await expect(firstValueFrom(err401$)).rejects.toThrow();
    expect(auth.status()?.authenticated).toBe(false);
    expect(navSpy).toHaveBeenCalledWith('/login');
  });
});
