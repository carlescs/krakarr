import { TranscodeAction, TranscodeRule, TranscodeStatus } from './models';

/** The server's default encoding options (a new rule's). */
export function defaultTranscodeAction(): TranscodeAction {
  return { codec: 'Hevc', preference: 'Auto', encoder: null, quality: 24, bitrateKbps: null, speed: 'Balanced', tenBit: true, forceMkv: false, minSavingsPercent: 10, keepOriginal: false };
}

/** A one-line description of encoding options ("HEVC, quality 24, Balanced, 10-bit"). */
export function describeTranscodeAction(a: TranscodeAction): string {
  const parts = [a.codec === 'Av1' ? 'AV1' : 'HEVC', a.bitrateKbps ? `${a.bitrateKbps} kb/s` : `quality ${a.quality}`, a.speed];
  if (a.encoder) parts.push(a.encoder);
  else if (a.preference !== 'Auto') parts.push(a.preference === 'HardwareOnly' ? 'hardware only' : 'software only');
  if (a.tenBit) parts.push('10-bit');
  if (a.forceMkv) parts.push('MKV');
  if (a.keepOriginal) parts.push('keep both files');
  parts.push(`keep if ≥ ${a.minSavingsPercent} % smaller`);
  return parts.join(', ');
}

/** Options to start a custom run from: the first enabled rule's, else the defaults. */
export function startingTranscodeAction(rules: TranscodeRule[]): TranscodeAction {
  const rule = rules.find(r => r.enabled);
  return rule ? { ...structuredClone(rule.action), keepOriginal: false } : defaultTranscodeAction();
}

/** One line on what the re-encoding worker is doing, or why it isn't, and the colour to show it in. */
export function transcodeState(s: TranscodeStatus): { text: string; tone: string } {
  if (!s.enabled) return { text: 'Disabled', tone: 'text-slate-400' };
  if (s.paused) return { text: 'Paused', tone: 'text-amber-300' };
  if (!s.inWindow) return { text: `Waiting for the window (${s.windowStart}–${s.windowEnd})`, tone: 'text-slate-400' };
  if (s.stats.running > 0) return { text: `Encoding ${s.stats.running} file(s)`, tone: 'text-emerald-300' };
  return { text: s.stats.queued > 0 ? 'Starting…' : 'Idle', tone: 'text-slate-300' };
}
