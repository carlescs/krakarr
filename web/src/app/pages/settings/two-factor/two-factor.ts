import { DatePipe } from '@angular/common';
import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { TwoFactorConfirmation, TwoFactorSetup, TwoFactorStatus } from '../../../core/models';
import { Toasts } from '../../../core/toast';

/** What the password or code is being asked for. */
type Action = 'disable' | 'recovery-codes';

/** The signed-in user's two-factor sign-in: set up with an authenticator app, recovery codes, turn off. */
@Component({
  selector: 'kr-two-factor-settings',
  imports: [FormsModule, DatePipe],
  templateUrl: './two-factor.html',
  styleUrl: './two-factor.scss',
})
export class TwoFactorSettings implements OnInit {
  private readonly api = inject(Api);
  private readonly auth = inject(Auth);
  private readonly toasts = inject(Toasts);
  protected readonly status = signal<TwoFactorStatus | null>(null);
  protected readonly busy = signal(false);
  /** The key being set up, until a code confirms it. */
  protected readonly setup = signal<TwoFactorSetup | null>(null);
  /** New recovery codes; they can't be shown again once dismissed. */
  protected readonly recoveryCodes = signal<string[] | null>(null);
  protected readonly confirming = signal<Action | null>(null);
  protected readonly withCode = signal(false);
  protected password = '';
  protected code = '';

  async ngOnInit() {
    await this.run(() => this.load());
  }

  private async load() { this.status.set(await this.api.twoFactor()); }

  protected begin() {
    return this.run(async () => {
      this.setup.set(await this.api.setupTwoFactor(this.password));
      this.clear();
    });
  }

  protected enable(setup: TwoFactorSetup) {
    return this.run(async () => {
      const { recoveryCodes } = await this.api.enableTwoFactor(setup.token, this.code.trim());
      this.recoveryCodes.set(recoveryCodes);
      this.setup.set(null);
      this.clear();
      this.toasts.success('Two-factor sign-in is on');
      await this.load();
      await this.auth.refresh(); // the role may have been waiting for a second factor
    });
  }

  protected ask(action: Action) {
    this.clear();
    this.withCode.set(false);
    this.confirming.set(action);
  }

  protected confirm(action: Action) {
    return this.run(async () => {
      const confirmation: TwoFactorConfirmation = this.withCode() ? { code: this.code.trim() } : { currentPassword: this.password };
      if (action === 'disable') {
        await this.api.disableTwoFactor(confirmation);
        this.recoveryCodes.set(null);
        this.toasts.success('Two-factor sign-in is off');
      } else {
        this.recoveryCodes.set((await this.api.newRecoveryCodes(confirmation)).recoveryCodes);
      }
      this.cancel();
      await this.load();
      if (action === 'disable') await this.auth.refresh();
    });
  }

  protected cancel() {
    this.setup.set(null);
    this.confirming.set(null);
    this.clear();
  }

  protected async copy(text: string) {
    try {
      await navigator.clipboard.writeText(text); // missing without HTTPS
      this.toasts.success('Copied to the clipboard');
    } catch {
      this.toasts.error('Could not copy. Select the text and copy it yourself.');
    }
  }

  private clear() { this.password = this.code = ''; }

  private async run(action: () => Promise<void>) {
    this.busy.set(true);
    try {
      await action();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
