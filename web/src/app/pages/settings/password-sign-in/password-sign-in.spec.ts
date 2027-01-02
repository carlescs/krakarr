import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Toasts } from '../../../core/toast';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { PasswordSignIn } from './password-sign-in';

async function render(enabled: boolean, passkeys: number, overrides: Parameters<typeof mockApi>[0] = {}) {
  const api = setupTest({
    api: mockApi({
      passwordSignIn: async () => ({ enabled }), setPasswordSignIn: async () => undefined,
      authStatus: async () => ({ setupRequired: false, authenticated: true, username: 'tester', role: 'Admin' }), ...overrides,
    }),
  });
  const fixture = TestBed.createComponent(PasswordSignIn);
  fixture.componentRef.setInput('passkeys', passkeys);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement, messages: () => TestBed.inject(Toasts).items().map(t => t.message) };
}

describe('PasswordSignIn', () => {
  it('is offered once there is a passkey', async () => {
    const { fixture, el } = await render(true, 0);
    expect(text(el)).toBe('');
    fixture.componentRef.setInput('passkeys', 1);
    await settle(fixture);
    expect(text(el)).toContain('Password sign-in is on');
  });

  it('turns off after confirming the password', async () => {
    const { api, fixture, el, messages } = await render(true, 1);
    button(el, 'Turn off password sign-in').click();
    await settle(fixture);
    expect(text(el)).toContain('If you lose your passkeys');
    type(el, '#ps-password', 'secret');
    await settle(fixture);
    button(el, 'Turn off').click();
    await settle(fixture);
    expect(api.setPasswordSignIn).toHaveBeenCalledWith(false, 'secret');
    expect(api.authStatus).toHaveBeenCalled();
    expect(text(el)).toContain('Password sign-in is off');
    expect(messages()).toEqual(['Password sign-in is off']);
  });

  it('turns back on, and stays as it was when that fails', async () => {
    const { fixture, el, messages } = await render(false, 1, { setPasswordSignIn: async () => { throw new Error('Current password is incorrect'); } });
    button(el, 'Turn on password sign-in').click();
    await settle(fixture);
    type(el, '#ps-password', 'wrong');
    await settle(fixture);
    button(el, 'Turn on').click();
    await settle(fixture);
    expect(messages()).toEqual(['Current password is incorrect']);
    expect(text(el)).toContain('Password sign-in is off');
  });
});
