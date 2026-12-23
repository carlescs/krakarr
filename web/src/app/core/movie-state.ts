import { MovieListItem } from './models';

/**
 * Where a library movie stands. "Unreleased" is monitored without a file but below its minimum availability (not out
 * yet), so it isn't searched for; "missing" is monitored, out and still without a file.
 */
export type MovieState = 'downloaded' | 'downloading' | 'missing' | 'unreleased' | 'unmonitored';

/** Label, text colour and dot/bar colour of each state. */
export const MOVIE_STATES: Record<MovieState, { label: string; text: string; bg: string }> = {
  downloaded: { label: 'Downloaded', text: 'text-emerald-300', bg: 'bg-emerald-500' },
  downloading: { label: 'Downloading', text: 'text-accent-300', bg: 'bg-accent-500' },
  missing: { label: 'Missing', text: 'text-amber-300', bg: 'bg-amber-500' },
  unreleased: { label: 'Not released', text: 'text-slate-300', bg: 'bg-slate-400' },
  unmonitored: { label: 'Unmonitored', text: 'text-slate-500', bg: 'bg-slate-600' },
};

type MovieStateFields = Pick<MovieListItem, 'hasFile' | 'monitored'> & { isAvailable?: boolean };

/** A row without `isAvailable` (an older server) counts as available, as before. */
export function movieState(m: MovieStateFields, progress: number | null | undefined): MovieState {
  if (m.hasFile) return 'downloaded';
  if (progress != null) return 'downloading';
  if (!m.monitored) return 'unmonitored';
  return m.isAvailable === false ? 'unreleased' : 'missing';
}
