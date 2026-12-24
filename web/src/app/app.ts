import { Component, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { BackNavigation } from './core/back-navigation';
import { ScrollRestoration } from './core/scroll-restoration';
import { Theme } from './core/theme';
import { DialogHost } from './shared/dialog-host/dialog-host';
import { ToastHost } from './shared/toast-host/toast-host';

@Component({
  selector: 'kr-root',
  imports: [RouterOutlet, ToastHost, DialogHost],
  templateUrl: './app.html',
  styleUrl: './app.scss',
})
export class App {
  protected readonly theme = inject(Theme);

  constructor() {
    inject(ScrollRestoration).start();
    inject(BackNavigation).start();
  }
}
