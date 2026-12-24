import { Component, OnInit, inject, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { TranscodeSettings } from '../../../core/models';
import { Toasts } from '../../../core/toast';
import { SavedValues, UnsavedChanges } from '../../../core/unsaved-changes';

/** Admin settings for re-encoding: tools, scratch space, how many encodes run and when. */
@Component({
  selector: 'kr-transcode-settings',
  imports: [FormsModule],
  templateUrl: './transcode-settings.html',
  styleUrl: './transcode-settings.scss',
})
export class TranscodeSettingsForm implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  readonly saved = output<TranscodeSettings>();
  protected readonly settings = signal<TranscodeSettings | null>(null);
  protected readonly saving = signal(false);
  /** Encode only between these times (both empty = any time). */
  protected windowEnabled = false;
  private readonly unsaved = inject(UnsavedChanges);
  private readonly savedValues = new SavedValues<{ settings: TranscodeSettings; windowEnabled: boolean }>();

  constructor() {
    this.unsaved.track('reencoding', () =>
      this.savedValues.changed('settings', this.settings()) || this.savedValues.changed('windowEnabled', this.windowEnabled));
  }

  private keep(s: TranscodeSettings) {
    this.settings.set(s);
    this.savedValues.set('settings', s);
    this.savedValues.set('windowEnabled', this.windowEnabled);
  }

  async ngOnInit() {
    try {
      const s = await this.api.transcodeSettings();
      this.windowEnabled = !!(s.windowStart && s.windowEnd);
      this.keep(s);
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  protected async save() {
    const s = this.settings();
    if (!s) return;
    const blank = (v: string | null) => (v?.trim() ? v.trim() : null);
    const body: TranscodeSettings = {
      ...s,
      ffmpegPath: blank(s.ffmpegPath), ffprobePath: blank(s.ffprobePath), cacheDirectory: blank(s.cacheDirectory), hardwareDevice: blank(s.hardwareDevice),
      windowStart: this.windowEnabled ? blank(s.windowStart) : null, windowEnd: this.windowEnabled ? blank(s.windowEnd) : null,
    };
    this.saving.set(true);
    try {
      const result = await this.api.saveTranscodeSettings(body);
      this.keep(result);
      this.toasts.show('Re-encoding settings saved');
      this.saved.emit(result);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
      this.unsaved.check();
    }
  }
}
