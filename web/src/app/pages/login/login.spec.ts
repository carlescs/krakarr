import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Auth } from '../../core/auth';
import { stubPasskeys } from '../../../testing/passkeys';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { LoginPage } from './login';

async function render(api: ReturnType<typeof mockApi>, setupRequired: boolean) {
  setupTest({ api });
  TestBed.inject(Auth).status.set({ setupRequired, authenticated: false });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LoginPage);
  await settle(fixture);
  return { fixture, navigate, el: fixture.nativeElement as HTMLElement };
}

describe('LoginPage', () => {
  afterEach(() => { vi.unstubAllGlobals(); vi.restoreAllMocks(); });

  it('signs in with a passkey', async () => {
    const credentials = stubPasskeys({ authenticatorData: new Uint8Array([4]).buffer, signature: new Uint8Array([5]).buffer, userHandle: null });
    const api = mockApi({
      passkeyLoginOptions: async () => ({ challenge: 'AQI', rpId: 'localhost', userVerification: 'required' }),
      passkeyLogin: async () => undefined,
      authStatus: async () => ({ setupRequired: false, authenticated: true }),
    });
    const { fixture, navigate, el } = await render(api, false);
    expect(api.passkeyLoginOptions).toHaveBeenCalledTimes(1);
    button(el, 'Sign in with a passkey').click();
    // The challenge was fetched with the page, so the browser is asked within the click, not after a round trip.
    expect(credentials.get).toHaveBeenCalled();
    await settle(fixture);
    expect(api.passkeyLoginOptions).toHaveBeenCalledTimes(1);
    expect(api.passkeyLogin).toHaveBeenCalledWith({
      id: 'Aw', rawId: 'Aw', type: 'public-key',
      response: { clientDataJSON: 'AQ', authenticatorData: 'BA', signature: 'BQ', userHandle: null },
    });
    expect(navigate).toHaveBeenCalledWith('/');
  });

  it('fetches a new challenge after a failed passkey sign-in', async () => {
    const credentials = stubPasskeys();
    credentials.get.mockRejectedValueOnce(new DOMException('cancelled', 'NotAllowedError'));
    const api = mockApi({ passkeyLoginOptions: async () => ({ challenge: 'AQI', rpId: 'localhost', timeout: 300_000 }) });
    const { fixture, el } = await render(api, false);
    button(el, 'Sign in with a passkey').click();
    await settle(fixture);
    expect(api.passkeyLoginOptions).toHaveBeenCalledTimes(2);
    expect(credentials.get).toHaveBeenCalledTimes(1);
    button(el, 'Sign in with a passkey').click();
    expect(credentials.get).toHaveBeenCalledTimes(2);
  });

  it('replaces a challenge that is about to expire', async () => {
    const credentials = stubPasskeys({ authenticatorData: new Uint8Array([4]).buffer, signature: new Uint8Array([5]).buffer, userHandle: null });
    const now = vi.spyOn(Date, 'now').mockReturnValue(1_000_000);
    const api = mockApi({
      passkeyLoginOptions: async () => ({ challenge: 'AQI', rpId: 'localhost', timeout: 300_000 }),
      passkeyLogin: async () => undefined,
      authStatus: async () => ({ setupRequired: false, authenticated: true }),
    });
    const { fixture, el } = await render(api, false);
    now.mockReturnValue(1_000_000 + 280_000);
    button(el, 'Sign in with a passkey').click();
    await settle(fixture);
    expect(api.passkeyLoginOptions).toHaveBeenCalledTimes(2);
    expect(credentials.get).toHaveBeenCalledTimes(1);
    expect(api.passkeyLogin).toHaveBeenCalled();
  });

  it('hides the passkey button where passkeys are unavailable', async () => {
    vi.stubGlobal('isSecureContext', false);
    const { el } = await render(mockApi(), false);
    expect(() => button(el, 'Sign in with a passkey')).toThrow();
  });

  it('signs in and opens the home page', async () => {
    const api = mockApi({ login: async () => undefined, authStatus: async () => ({ setupRequired: false, authenticated: true }) });
    const { fixture, navigate, el } = await render(api, false);
    expect(text(el, 'h1')).toBe('Sign in to Krakarr');
    expect(el.querySelector('#setupToken')).toBeNull();
    type(el, '#username', 'admin');
    type(el, '#password', 'secret');
    button(el, 'Sign in').click();
    await settle(fixture);
    expect(api.login).toHaveBeenCalledWith('admin', 'secret');
    expect(navigate).toHaveBeenCalledWith('/');
  });

  it('creates the first account with the setup token', async () => {
    const api = mockApi({ setup: async () => undefined, authStatus: async () => ({ setupRequired: false, authenticated: true }) });
    const { fixture, navigate, el } = await render(api, true);
    expect(text(el, 'h1')).toBe('Welcome to Krakarr');
    type(el, '#setupToken', ' token ');
    type(el, '#username', 'admin');
    type(el, '#password', 'password1');
    button(el, 'Create account').click();
    await settle(fixture);
    expect(api.setup).toHaveBeenCalledWith('admin', 'password1', 'token');
    expect(navigate).toHaveBeenCalledWith('/settings');
  });

  it('shows errors', async () => {
    const api = mockApi({ login: async () => { throw new Error('Invalid username or password'); } });
    const { fixture, navigate, el } = await render(api, false);
    button(el, 'Sign in').click();
    await settle(fixture);
    expect(text(el)).toContain('Invalid username or password');
    expect(navigate).not.toHaveBeenCalled();
  });
});
