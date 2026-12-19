import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../core/api';
import { EncodeSpeed, EncoderCapability, EncoderPreference, TargetCodec, TranscodeAction, TranscodeScanResult, TranscodeScope } from '../../core/models';
import { Toasts } from '../../core/toast';
import { defaultTranscodeAction, startingTranscodeAction } from '../../core/transcoding';
import { Modal } from '../modal/modal';

/**
 * Re-encodes a movie, series, season or episode with options chosen for that run alone, instead of the rules: codec,
 * encoder, quality or bitrate, speed… It starts from the first enabled rule's options. Every file in scope with a known
 * codec qualifies, even one already in the target codec; the title's "never re-encode" still holds.
 */
@Component({
  selector: 'kr-custom-transcode',
  imports: [FormsModule, Modal],
  templateUrl: './custom-transcode.html',
  styleUrl: './custom-transcode.scss',
})
export class CustomTranscodeDialog implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  /** What is re-encoded ("S01E01", "this movie", "season 2"…). */
  readonly label = input.required<string>();
  readonly scope = input.required<TranscodeScope>();

  readonly closed = output<void>();
  /** The queue answered (whether or not it queued anything): the parent reports it and closes the dialog. */
  readonly queued = output<TranscodeScanResult>();

  protected readonly options = signal<TranscodeAction>(defaultTranscodeAction());
  protected readonly encoders = signal<EncoderCapability[]>([]);
  /** What is running: a check or the queuing. */
  protected readonly busy = signal<'check' | 'queue' | null>(null);
  protected readonly preview = signal<TranscodeScanResult | null>(null);

  protected readonly targets: { id: TargetCodec; label: string }[] = [{ id: 'Hevc', label: 'HEVC (H.265)' }, { id: 'Av1', label: 'AV1' }];
  protected readonly preferences: { id: EncoderPreference; label: string }[] = [
    { id: 'Auto', label: 'Hardware, else software' }, { id: 'HardwareOnly', label: 'Hardware only' }, { id: 'SoftwareOnly', label: 'Software only' },
  ];
  protected readonly speeds: EncodeSpeed[] = ['Fast', 'Balanced', 'Slow'];
  /** Encoders that work here for the chosen codec. */
  protected readonly available = computed(() => this.encoders().filter(e => e.works && e.codec === this.options().codec));

  ngOnInit() {
    this.api.transcodeRules().then(rules => this.options.set(startingTranscodeAction(rules))).catch(() => { /* the defaults stay */ });
    this.api.transcodeEncoders().then(c => this.encoders.set(c.encoders)).catch(() => { /* a named encoder just can't be picked */ });
  }

  /** Changes one option; a new codec drops a named encoder, which encodes one codec only. */
  protected set<K extends keyof TranscodeAction>(key: K, value: TranscodeAction[K]) {
    this.options.update(o => ({ ...o, [key]: value, ...(key === 'codec' && value !== o.codec ? { encoder: null } : {}) }));
    this.preview.set(null);
  }

  protected bitrate(value: unknown) {
    const n = Number(value);
    this.set('bitrateKbps', value === '' || value == null || Number.isNaN(n) || n <= 0 ? null : n);
  }

  /** Lists which files these options would re-encode; nothing is queued. */
  protected async check() {
    this.busy.set('check');
    try {
      this.preview.set(await this.api.previewTranscode({ ...this.scope(), options: this.options() }));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }

  protected async queue() {
    this.busy.set('queue');
    try {
      this.queued.emit(await this.api.queueTranscode({ ...this.scope(), options: this.options() }));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }
}
