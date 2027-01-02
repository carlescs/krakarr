import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';
import { Api } from './api';
import { AuthStatus, UserRole } from './models';
import { PasskeyRequestOptionsJson, credentialToJson, toRequestOptions } from './passkeys';
import { forgetThisDevice } from './push';

/** Used when the server doesn't say how long its passkey challenges last. */
const DEFAULT_PASSKEY_TIMEOUT_MS = 5 * 60_000;
/** A prepared challenge is replaced this long before the server would expire it. */
const PASSKEY_MARGIN_MS = 30_000;

@Injectable({ providedIn: 'root' })
export class Auth {
  private readonly api = inject(Api);
  readonly status = signal<AuthStatus | null>(null);
  readonly role = computed<UserRole>(() => this.status()?.role ?? 'User');
  /** Admins: settings, indexers, users and everything else. */
  readonly isAdmin = computed(() => this.role() === 'Admin');
  /** Admins and managers: manage the library and downloads. Plain users only browse. */
  readonly isStaff = computed(() => this.role() === 'Admin' || this.role() === 'Manager');

  async refresh(): Promise<AuthStatus> {
    const s = await this.api.authStatus();
    this.status.set(s);
    return s;
  }

  async login(username: string, password: string, code?: string) {
    await this.api.login(username, password, code);
    await this.refresh();
  }

  /** A sign-in challenge fetched ahead of the click (see `preparePasskeyLogin`), with when it stops being usable. */
  private preparedPasskey: { options: PasskeyRequestOptionsJson; usableUntil: number } | null = null;
  private preparingPasskey: Promise<void> | null = null;

  /**
   * Fetches a passkey sign-in challenge ahead of time, so that `loginWithPasskey` can ask the browser for a passkey
   * straight from the click. Browsers only let a page use WebAuthn shortly after a user gesture (Safari about a
   * second), so waiting for the server first made sign-ins fail with "timed out or not allowed" when it was slow to
   * answer. Failures are ignored: `loginWithPasskey` then fetches a challenge itself and reports the error.
   */
  preparePasskeyLogin(): Promise<void> {
    if (this.preparedPasskey && this.preparedPasskey.usableUntil > Date.now()) return Promise.resolve();
    if (this.preparingPasskey) return this.preparingPasskey;
    this.preparingPasskey = this.api.passkeyLoginOptions()
      .then(options => {
        const fetched = Date.now();
        this.preparedPasskey = { options, usableUntil: fetched + (options.timeout ?? DEFAULT_PASSKEY_TIMEOUT_MS) - PASSKEY_MARGIN_MS };
      })
      .catch(() => undefined)
      .finally(() => { this.preparingPasskey = null; });
    return this.preparingPasskey;
  }

  /** Asks the browser for one of the user's passkeys and signs in with it. Throws when cancelled or rejected. */
  async loginWithPasskey() {
    // No await before `credentials.get` when a challenge is ready: it must run while the click still counts.
    const options = this.takePreparedPasskey() ?? (await this.api.passkeyLoginOptions());
    const credential = await navigator.credentials.get({ publicKey: toRequestOptions(options) });
    if (!(credential instanceof PublicKeyCredential)) throw new DOMException('No passkey was selected', 'NotAllowedError');
    await this.api.passkeyLogin(credentialToJson(credential));
    await this.refresh();
  }

  /** The prepared challenge, if still usable, with the browser's timeout cut to what's left of it. Challenges are single-use. */
  private takePreparedPasskey(): PasskeyRequestOptionsJson | null {
    const prepared = this.preparedPasskey;
    this.preparedPasskey = null;
    const left = prepared ? prepared.usableUntil - Date.now() : 0;
    return prepared && left > 0 ? { ...prepared.options, timeout: left } : null;
  }

  async setup(username: string, password: string, setupToken: string) {
    await this.api.setup(username, password, setupToken);
    await this.refresh();
  }

  async logout() {
    await forgetThisDevice(this.api);
    await this.api.logout();
    this.status.set({ setupRequired: false, authenticated: false });
  }

  markLoggedOut() {
    const s = this.status();
    this.status.set({ setupRequired: s?.setupRequired ?? false, authenticated: false });
  }
}

export const authGuard: CanActivateFn = async () => {
  const auth = inject(Auth);
  const router = inject(Router);
  const status = auth.status() ?? (await auth.refresh().catch(() => null));
  if (status?.authenticated) return true;
  return router.createUrlTree(['/login']);
};

export const guestGuard: CanActivateFn = async () => {
  const auth = inject(Auth);
  const router = inject(Router);
  const status = auth.status() ?? (await auth.refresh().catch(() => null));
  return status?.authenticated ? router.createUrlTree(['/']) : true;
};

const RANK: Record<UserRole, number> = { Admin: 0, Manager: 1, User: 2 };

/** Route guard for pages that need at least <paramref name="min"/>; others land on Discover. */
export function roleGuard(min: UserRole): CanActivateFn {
  return async () => {
    const auth = inject(Auth);
    const router = inject(Router);
    const status = auth.status() ?? (await auth.refresh().catch(() => null));
    if (!status?.authenticated) return router.createUrlTree(['/login']);
    return RANK[status.role ?? 'User'] <= RANK[min] ? true : router.createUrlTree(['/discover']);
  };
}

/** Marks requests as coming from the app: the server refuses changes without this header, as another site's form can't send it. */
const APP_REQUEST = { 'X-Requested-With': 'krakarr' };

/** Marks each request as the app's own, and sends the user to the login page whenever an API call returns 401. */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(Auth);
  const router = inject(Router);
  return next(req.clone({ setHeaders: APP_REQUEST })).pipe(
    catchError((err: unknown) => {
      if (err instanceof HttpErrorResponse && err.status === 401 && !req.url.includes('/auth/')) {
        auth.markLoggedOut();
        router.navigateByUrl('/login');
      }
      return throwError(() => err);
    }),
  );
};
