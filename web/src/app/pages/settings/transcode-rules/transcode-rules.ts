import { Component, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { UnsavedChanges } from '../../../core/unsaved-changes';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { BytesPipe } from '../../../core/format';
import { Libraries } from '../../../core/libraries';
import {
  DYNAMIC_RANGES, EncodeSpeed, EncoderCapability, EncoderPreference, QualityProfile, RootFolder, SOURCE_CODECS, TargetCodec, TranscodeConditions, TranscodeRule, TranscodeScanResult,
} from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Toasts } from '../../../core/toast';
import { defaultTranscodeAction } from '../../../core/transcoding';

export const MAX_RULES = 50;

type ListCondition = 'codecs' | 'excludeCodecs' | 'dynamicRanges' | 'libraryIds' | 'rootFolders' | 'qualityProfileIds';

/** A new rule: H.264 to HEVC with the server's defaults, Dolby Vision left alone. */
export function newRule(name: string): TranscodeRule {
  return {
    name, enabled: true,
    conditions: {
      codecs: ['AVC'], excludeCodecs: [], minResolution: null, maxResolution: null, minBitrateMbps: null, minSizeMb: null,
      dynamicRanges: DYNAMIC_RANGES.filter(r => r !== 'DV'), bitDepth: null, libraryIds: [], rootFolders: [], qualityProfileIds: [], minAgeDays: 0,
    },
    action: defaultTranscodeAction(),
  };
}

/** Adds `value` to the list, or takes it out. */
export function toggle<T>(list: T[], value: T): T[] {
  return list.includes(value) ? list.filter(v => v !== value) : [...list, value];
}

/**
 * The rules that pick files to re-encode, tried in order (the first that matches a file wins), with a preview of what
 * they would pick in the library right now, unsaved edits included.
 */
@Component({
  selector: 'kr-transcode-rules',
  imports: [FormsModule, RouterLink, BytesPipe],
  templateUrl: './transcode-rules.html',
  styleUrl: './transcode-rules.scss',
})
export class TranscodeRules implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  protected readonly libraries = inject(Libraries).all;

  protected readonly rules = signal<TranscodeRule[] | null>(null);
  protected readonly presets = signal<TranscodeRule[]>([]);
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly folders = signal<RootFolder[]>([]);
  protected readonly encoders = signal<EncoderCapability[]>([]);
  /** Index of the rule open for editing. */
  protected readonly open = signal<number | null>(null);
  protected readonly dirty = signal(false);
  protected readonly saving = signal(false);
  protected readonly previewing = signal(false);
  protected readonly preview = signal<TranscodeScanResult | null>(null);

  protected readonly codecs = SOURCE_CODECS;
  protected readonly ranges = DYNAMIC_RANGES;
  protected readonly resolutions = [480, 576, 720, 1080, 1440, 2160];
  protected readonly targets: { id: TargetCodec; label: string }[] = [{ id: 'Hevc', label: 'HEVC (H.265)' }, { id: 'Av1', label: 'AV1' }];
  protected readonly preferences: { id: EncoderPreference; label: string }[] = [
    { id: 'Auto', label: 'Hardware, else software' }, { id: 'HardwareOnly', label: 'Hardware only' }, { id: 'SoftwareOnly', label: 'Software only' },
  ];
  protected readonly speeds: EncodeSpeed[] = ['Fast', 'Balanced', 'Slow'];
  protected readonly maxRules = MAX_RULES;
  protected readonly working = computed(() => this.encoders().filter(e => e.works));

  constructor() {
    const unsaved = inject(UnsavedChanges);
    unsaved.track('reencoding-rules', () => this.dirty());
    effect(() => {
      this.dirty();
      untracked(() => unsaved.check());
    });
  }

  async ngOnInit() {
    this.api.transcodePresets().then(p => this.presets.set(p)).catch(() => { /* presets are optional */ });
    this.api.qualityProfiles().then(p => this.profiles.set(p)).catch(() => { /* conditions on profiles just can't be edited */ });
    this.api.rootFolders().then(f => this.folders.set(f)).catch(() => { /* same */ });
    this.api.transcodeEncoders().then(c => this.encoders.set(c.encoders)).catch(() => { /* named encoders can't be picked */ });
    try {
      this.rules.set(await this.api.transcodeRules());
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  protected add(preset?: TranscodeRule) {
    const list = this.rules() ?? [];
    const base = preset ? structuredClone(preset) : newRule('Rule');
    let name = base.name;
    for (let n = 2; list.some(r => r.name === name); n++) name = `${base.name} ${n}`;
    this.rules.set([...list, { ...base, name }]);
    this.open.set(list.length);
    this.dirty.set(true);
  }

  protected addPreset(event: Event) {
    const select = event.target as HTMLSelectElement;
    const preset = this.presets().find(p => p.name === select.value);
    select.value = '';
    if (preset) this.add(preset);
  }

  protected async remove(index: number) {
    const rule = this.rules()?.[index];
    if (!rule || !(await this.dialogs.confirm(`Delete the rule "${rule.name}"?`, { okLabel: 'Delete', danger: true }))) return;
    this.rules.update(list => list?.filter((_, i) => i !== index) ?? null);
    this.open.set(null);
    this.dirty.set(true);
  }

  protected move(index: number, by: -1 | 1) {
    const list = [...(this.rules() ?? [])];
    const to = index + by;
    if (to < 0 || to >= list.length) return;
    [list[index], list[to]] = [list[to], list[index]];
    this.rules.set(list);
    if (this.open() === index) this.open.set(to);
    this.dirty.set(true);
  }

  protected async save() {
    const list = this.rules();
    if (!list) return;
    this.saving.set(true);
    try {
      this.rules.set(await this.api.saveTranscodeRules(list));
      this.dirty.set(false);
      this.toasts.show('Rules saved');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
    }
  }

  /** Lists what the rules as edited here would pick in the library; nothing is queued. */
  protected async runPreview() {
    this.previewing.set(true);
    try {
      this.preview.set(await this.api.previewTranscode({}, this.rules() ?? []));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.previewing.set(false);
    }
  }

  /** Encoders that work here for the rule's codec, for the "specific encoder" choice. */
  protected encodersFor(codec: TargetCodec) { return this.working().filter(e => e.codec === codec); }

  /** A named encoder that didn't pass detection here (still shown so the choice isn't lost). */
  protected unavailable(rule: TranscodeRule) {
    return !!rule.action.encoder && !this.encodersFor(rule.action.codec).some(e => e.encoder === rule.action.encoder);
  }

  protected summary(rule: TranscodeRule) {
    const c = rule.conditions;
    const parts = [c.codecs.length ? c.codecs.join('/') : 'Any codec'];
    if (c.minResolution || c.maxResolution) parts.push(`${c.minResolution ?? 0}–${c.maxResolution ?? '∞'}p`);
    if (c.minBitrateMbps) parts.push(`≥ ${c.minBitrateMbps} Mb/s`);
    if (c.minSizeMb) parts.push(`≥ ${c.minSizeMb} MB`);
    if (c.minAgeDays) parts.push(`older than ${c.minAgeDays} days`);
    const target = rule.action.codec === 'Av1' ? 'AV1' : 'HEVC';
    return `${parts.join(', ')} → ${target}, quality ${rule.action.bitrateKbps ? `${rule.action.bitrateKbps} kb/s` : rule.action.quality}`;
  }

  /** Adds or removes a value of one of a rule's list conditions. */
  protected flip<K extends ListCondition>(conditions: TranscodeConditions, key: K, value: TranscodeConditions[K][number]) {
    const lists = conditions as unknown as Record<K, unknown[]>;
    lists[key] = toggle(lists[key], value);
    this.dirty.set(true);
  }

  protected changed() { this.dirty.set(true); }

  protected numberOrNull(value: unknown): number | null {
    return value === '' || value == null || Number.isNaN(Number(value)) ? null : Number(value);
  }
}
