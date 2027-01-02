import { Component, OnInit, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { Toasts } from '../../../core/toast';

/** Turns signing in with the password off once the user has a passkey, and back on. Part of the passkeys card. */
@Component({
  selector: 'kr-password-sign-in',
  imports: [FormsModule],
  templateUrl: './password-sign-in.html',
  styleUrl: './password-sign-in.scss',
})
export class PasswordSignIn implements OnInit {
  private readonly api = inject(Api);
  private readonly auth = inject(Auth);
  private readonly toasts = inject(Toasts);
  /** How many passkeys the user has: without one, the password is their only way in. */
  readonly passkeys = input.required<number>();
  /** Null until known. */
  protected readonly enabled = signal<boolean | null>(null);
  protected readonly confirming = signal(false);
  protected readonly busy = signal(false);
  protected password = '';

  async ngOnInit() {
    try {
      this.enabled.set((await this.api.passwordSignIn()).enabled);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  protected cancel() {
    this.confirming.set(false);
    this.password = '';
  }

  protected async change(enabled: boolean) {
    this.busy.set(true);
    try {
      await this.api.setPasswordSignIn(enabled, this.password);
      this.enabled.set(enabled);
      this.cancel();
      this.toasts.success(enabled ? 'You can sign in with your password again' : 'Password sign-in is off');
      await this.auth.refresh(); // it counts as a second factor, which the role may have been waiting for
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
