import { Component, OnInit, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api } from '../../core/api';
import { DirectoryListing } from '../../core/models';
import { Modal } from '../modal/modal';

/** Dialog to pick a folder on the server (admins only: it lists the server's directories). */
@Component({
  selector: 'kr-folder-browser',
  imports: [FormsModule, Modal],
  templateUrl: './folder-browser.html',
  styleUrl: './folder-browser.scss',
})
export class FolderBrowser implements OnInit {
  private readonly api = inject(Api);

  readonly title = input('Choose a folder');
  /** Folder to open first. */
  readonly start = input('/');
  readonly picked = output<string>();
  readonly closed = output<void>();

  protected readonly listing = signal<DirectoryListing | null>(null);
  protected path = '/';

  ngOnInit() {
    this.path = this.start() || '/';
    void this.browse(this.path);
  }

  protected async browse(path: string) {
    try {
      const listing = await this.api.browse(path);
      this.path = listing.path;
      this.listing.set(listing);
    } catch {
      // A folder that doesn't exist yet can still be typed: it is created when the root folder is added.
      this.path = path;
      this.listing.set({ path, directories: [] });
    }
  }
}
