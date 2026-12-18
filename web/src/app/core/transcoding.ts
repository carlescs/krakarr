import { TranscodeStatus } from './models';

/** One line on what the re-encoding worker is doing, or why it isn't, and the colour to show it in. */
export function transcodeState(s: TranscodeStatus): { text: string; tone: string } {
  if (!s.enabled) return { text: 'Disabled', tone: 'text-slate-400' };
  if (s.paused) return { text: 'Paused', tone: 'text-amber-300' };
  if (!s.inWindow) return { text: `Waiting for the window (${s.windowStart}–${s.windowEnd})`, tone: 'text-slate-400' };
  if (s.stats.running > 0) return { text: `Encoding ${s.stats.running} file(s)`, tone: 'text-emerald-300' };
  return { text: s.stats.queued > 0 ? 'Starting…' : 'Idle', tone: 'text-slate-300' };
}
