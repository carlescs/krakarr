import { Component, DestroyRef, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { passkeyErrorMessage, passkeysSupported } from '../../core/passkeys';

@Component({
  selector: 'kr-login',
  imports: [FormsModule],
  templateUrl: './login.html',
  styleUrl: './login.scss',
})
export class LoginPage implements OnInit {
  private readonly auth = inject(Auth);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly setup = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly passkeys = passkeysSupported();
  protected username = '';
  protected password = '';
  protected setupToken = '';

  async ngOnInit() {
    const status = this.auth.status() ?? (await this.auth.refresh());
    this.setup.set(status.setupRequired);
    if (this.passkeys && !status.setupRequired) {
      void this.auth.preparePasskeyLogin();
      // A challenge left on a background tab expires; replace it when the user comes back rather than on a timer.
      const onVisible = () => { if (document.visibilityState === 'visible') void this.auth.preparePasskeyLogin(); };
      document.addEventListener('visibilitychange', onVisible);
      this.destroyRef.onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
    }
  }

  async submit() {
    this.busy.set(true);
    this.error.set(null);
    try {
      if (this.setup()) await this.auth.setup(this.username, this.password, this.setupToken.trim());
      else await this.auth.login(this.username, this.password);
      this.router.navigateByUrl(this.setup() ? '/settings' : '/');
    } catch (e) {
      this.error.set(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  async signInWithPasskey() {
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.auth.loginWithPasskey();
      this.router.navigateByUrl('/');
    } catch (e) {
      this.error.set(passkeyErrorMessage(e));
      void this.auth.preparePasskeyLogin(); // the challenge was used up; have a new one ready for the next try
    } finally {
      this.busy.set(false);
    }
  }
}
