import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../core/api';
import { MediaRequest, MediaType, QualityProfile } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/** Asks an admin or manager to switch a library movie or series to another quality profile (for plain users). */
@Component({
  selector: 'kr-quality-request-modal',
  imports: [FormsModule, Modal],
  templateUrl: './quality-request-modal.html',
  styleUrl: './quality-request-modal.scss',
})
export class QualityRequestModal {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  readonly mediaType = input.required<MediaType>();
  readonly libraryId = input.required<number>();
  readonly title = input.required<string>();
  readonly currentProfileId = input.required<number>();
  readonly profiles = input.required<QualityProfile[]>();

  readonly requested = output<MediaRequest>();
  readonly closed = output<void>();

  protected readonly currentProfileName = computed(() =>
    this.profiles().find(p => p.id === this.currentProfileId())?.name ?? 'Current');
  protected readonly availableProfiles = computed(() =>
    this.profiles().filter(p => p.id !== this.currentProfileId()));

  protected readonly selectedProfileId = signal<number>(0);
  protected readonly sending = signal(false);

  constructor() {
    effect(() => {
      const options = this.availableProfiles();
      const selected = this.selectedProfileId();
      if (options.length > 0 && !options.some(p => p.id === selected)) {
        this.selectedProfileId.set(options[0].id);
      }
    });
  }

  async send() {
    const profileId = this.selectedProfileId();
    if (!profileId) return;
    this.sending.set(true);
    try {
      const request = await this.api.requestQuality(this.mediaType(), this.libraryId(), profileId);
      const profileName = request.qualityProfileName ?? this.profiles().find(p => p.id === profileId)?.name ?? 'another quality';
      this.toasts.success(`Requested ${profileName} for ${request.title}`);
      this.requested.emit(request);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.sending.set(false);
    }
  }
}
