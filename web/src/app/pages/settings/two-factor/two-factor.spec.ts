import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Toasts } from '../../../core/toast';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { TwoFactorSettings } from './two-factor';

const off = { enabled: false, enabledAt: null, recoveryCodesLeft: 0 };
const on = { enabled: true, enabledAt: '2027-01-02T00:00:00Z', recoveryCodesLeft: 10 };
const setup = { key: 'MZXW6YTB', uri: 'otpauth://totp/x', qr: { size: 29, path: 'M4 4h7v1h-7z' }, token: 'token' };

async function render(api: ReturnType<typeof mockApi>) {
  setupTest({ api });
  const fixture = TestBed.createComponent(TwoFactorSettings);
  await settle(fixture);
  return { fixture, el: fixture.nativeElement as HTMLElement, messages: () => TestBed.inject(Toasts).items().map(t => t.message) };
}

describe('TwoFactorSettings', () => {
  it('sets up an app, then shows the recovery codes once', async () => {
    let status = off as typeof off | typeof on;
    const api = mockApi({
      twoFactor: async () => status,
      setupTwoFactor: async () => setup,
      enableTwoFactor: async () => { status = on; return { recoveryCodes: ['AAAA-BBBB', 'CCCC-DDDD'] }; },
    });
    const { fixture, el, messages } = await render(api);
    type(el, '#tf-password', 'secret');
    await settle(fixture);
    button(el, 'Set up two-factor').click();
    await settle(fixture);
    expect(api.setupTwoFactor).toHaveBeenCalledWith('secret');
    expect(el.querySelector('svg')?.getAttribute('viewBox')).toBe('0 0 29 29');
    expect(el.querySelector('svg path')?.getAttribute('d')).toBe(setup.qr.path);
    expect(text(el, '.two-factor-key')).toBe('MZXW6YTB');

    type(el, '#tf-code', ' 123456 ');
    await settle(fixture);
    button(el, 'Turn on').click();
    await settle(fixture);
    expect(api.enableTwoFactor).toHaveBeenCalledWith('token', '123456');
    expect(el.querySelector('svg')).toBeNull();
    expect([...el.querySelectorAll('.recovery-codes li')].map(n => n.textContent)).toEqual(['AAAA-BBBB', 'CCCC-DDDD']);
    expect(text(el)).toContain('10 recovery codes left');
    expect(messages()).toEqual(['Two-factor sign-in is on']);

    button(el, "I've saved them").click();
    await settle(fixture);
    expect(el.querySelector('.recovery-codes')).toBeNull();
  });

  it('keeps the setup open after a wrong code', async () => {
    const api = mockApi({
      twoFactor: async () => off, setupTwoFactor: async () => setup, enableTwoFactor: async () => { throw new Error('That code is wrong'); },
    });
    const { fixture, el, messages } = await render(api);
    type(el, '#tf-password', 'secret');
    await settle(fixture);
    button(el, 'Set up two-factor').click();
    await settle(fixture);
    type(el, '#tf-code', '000000');
    await settle(fixture);
    button(el, 'Turn on').click();
    await settle(fixture);
    expect(messages()).toEqual(['That code is wrong']);
    expect(el.querySelector('svg')).not.toBeNull();
  });

  it('turns off with the password', async () => {
    let status = on as typeof off | typeof on;
    const api = mockApi({ twoFactor: async () => status, disableTwoFactor: async () => { status = off; } });
    const { fixture, el, messages } = await render(api);
    button(el, 'Turn off two-factor').click();
    await settle(fixture);
    type(el, '#tf-confirm-password', 'secret');
    await settle(fixture);
    button(el, 'Turn off').click();
    await settle(fixture);
    expect(api.disableTwoFactor).toHaveBeenCalledWith({ currentPassword: 'secret' });
    expect(messages()).toEqual(['Two-factor sign-in is off']);
    expect(el.querySelector('#tf-password')).not.toBeNull();
  });

  it('makes new recovery codes with a code', async () => {
    const api = mockApi({ twoFactor: async () => on, newRecoveryCodes: async () => ({ recoveryCodes: ['EEEE-FFFF'] }) });
    const { fixture, el } = await render(api);
    button(el, 'New recovery codes').click();
    await settle(fixture);
    button(el, 'Use a code instead').click();
    await settle(fixture);
    type(el, '#tf-confirm-code', '123456');
    await settle(fixture);
    button(el, 'Make new codes').click();
    await settle(fixture);
    expect(api.newRecoveryCodes).toHaveBeenCalledWith({ code: '123456' });
    expect(text(el, '.recovery-codes')).toBe('EEEE-FFFF');
  });
});
