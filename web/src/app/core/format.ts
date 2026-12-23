import { Pipe, PipeTransform } from '@angular/core';

/** A value the API may leave out or send as null. */
export type Maybe<T> = T | null | undefined;

export function formatBytes(bytes: Maybe<number>, decimals = 1): string {
  if (!bytes || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  const i = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
  return `${(bytes / Math.pow(1024, i)).toFixed(i === 0 ? 0 : decimals)} ${units[i]}`;
}

export function formatDuration(seconds: Maybe<number>): string {
  if (seconds == null || !Number.isFinite(seconds)) return '∞';
  const s = Math.max(0, Math.round(seconds));
  const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  if (d) return `${d}d ${h}h`;
  if (h) return `${h}h ${m}m`;
  if (m) return `${m}m ${sec}s`;
  return `${sec}s`;
}

export function relativeTime(iso: Maybe<string>): string {
  if (!iso) return '';
  const diff = (Date.now() - new Date(iso).getTime()) / 1000;
  if (diff < 60) return 'just now';
  if (diff < 3600) return `${Math.floor(diff / 60)} min ago`;
  if (diff < 86400) return `${Math.floor(diff / 3600)} h ago`;
  if (diff < 86400 * 30) return `${Math.floor(diff / 86400)} d ago`;
  return new Date(iso).toLocaleDateString();
}

/** Where a show airs: "Airs on Netflix", or "Aired on AMC" once it has ended. Empty without a network. */
export function airsOn(network: Maybe<string>, status: Maybe<string>): string {
  if (!network) return '';
  return `${status === 'Ended' ? 'Aired' : 'Airs'} on ${network}`;
}

@Pipe({ name: 'bytes' })
export class BytesPipe implements PipeTransform {
  transform(value: Maybe<number>, decimals = 1) { return formatBytes(value, decimals); }
}

@Pipe({ name: 'speed' })
export class SpeedPipe implements PipeTransform {
  transform(value: Maybe<number>) { return value ? `${formatBytes(value)}/s` : '—'; }
}

@Pipe({ name: 'duration' })
export class DurationPipe implements PipeTransform {
  transform(value: Maybe<number>) { return formatDuration(value); }
}

@Pipe({ name: 'ago' })
export class AgoPipe implements PipeTransform {
  transform(value: Maybe<string>) { return relativeTime(value); }
}

/** Text colour for a custom format score: positive scores stand out, negative ones warn, zero stays muted. */
export function scoreClass(score: Maybe<number>): string {
  if (!score) return 'text-slate-400';
  return score > 0 ? 'text-emerald-400' : 'text-rose-300';
}
