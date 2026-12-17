import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { Api, errorMessage } from '../../../core/api';
import { EncoderCapability, HardwareBackend, TranscodeCapabilities } from '../../../core/models';
import { Toasts } from '../../../core/toast';

const BACKEND_NAMES: Record<HardwareBackend, string> = {
  Software: 'Software (CPU)', Vaapi: 'VA-API (Intel, AMD)', Qsv: 'Intel Quick Sync', Nvenc: 'NVIDIA NVENC', Rkmpp: 'Rockchip MPP', V4l2m2m: 'V4L2 (Raspberry Pi and other ARM boards)',
};

/** Which encoders this host's ffmpeg has and which passed a test encode, plus what to do when none works. */
@Component({
  selector: 'kr-transcode-encoders',
  imports: [DatePipe],
  templateUrl: './transcode-encoders.html',
  styleUrl: './transcode-encoders.scss',
})
export class TranscodeEncoders implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  protected readonly caps = signal<TranscodeCapabilities | null>(null);
  protected readonly detecting = signal(false);
  protected readonly hardware = computed(() => this.caps()?.encoders.filter(e => e.hardware) ?? []);
  protected readonly software = computed(() => this.caps()?.encoders.filter(e => !e.hardware) ?? []);
  /** Hardware encoders the ffmpeg build has but that failed: usually a missing device or driver in the container. */
  protected readonly hardwareFailed = computed(() => this.hardware().some(e => e.listed && !e.works));
  /** The ffmpeg found has none of the encoders (the default image's cut-down one). */
  protected readonly noneListed = computed(() => !!this.caps() && !this.caps()!.error && !this.caps()!.encoders.some(e => e.listed));
  protected readonly anyHardware = computed(() => this.hardware().some(e => e.works));

  async ngOnInit() {
    try {
      this.caps.set(await this.api.transcodeEncoders());
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  protected async detect() {
    this.detecting.set(true);
    try {
      this.caps.set(await this.api.detectTranscodeEncoders());
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.detecting.set(false);
    }
  }

  protected backend(e: EncoderCapability) { return BACKEND_NAMES[e.backend] ?? e.backend; }

  protected codec(e: EncoderCapability) { return e.codec === 'Av1' ? 'AV1' : 'HEVC'; }
}
