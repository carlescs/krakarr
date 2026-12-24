import { MovieListItem } from './models';

/**
 * Where a library movie stands. "Unreleased" is monitored without a file but below its minimum availability (not out
 * yet), so it isn't searched for; "missing" is monitored, out and still without a file.
 */
export type MovieState = 'downloaded' | 'downloading' | 'missing' | 'unreleased' | 'unmonitored';

/** Label, text colour, dot/bar colour and poster icon (24x24 outline path; none when there is nothing left to do) of each state. */
export const MOVIE_STATES: Record<MovieState, { label: string; text: string; bg: string; icon?: string }> = {
  downloaded: { label: 'Downloaded', text: 'text-emerald-300', bg: 'bg-emerald-500' },
  downloading: { label: 'Downloading', text: 'text-accent-300', bg: 'bg-accent-500', icon: 'M12 4.5v15m0 0 6-6m-6 6-6-6' },
  missing: { label: 'Missing', text: 'text-rose-300', bg: 'bg-rose-500', icon: 'M12 5v9m0 4.5v.01' },
  unreleased: { label: 'Not released', text: 'text-amber-300', bg: 'bg-amber-500', icon: 'M12 6v6l4 2' },
  unmonitored: { label: 'Unmonitored', text: 'text-slate-400', bg: 'bg-slate-500', icon: 'M6 12h12' },
};

type MovieStateFields = Pick<MovieListItem, 'hasFile' | 'monitored'> & { isAvailable?: boolean };

/** A row without `isAvailable` (an older server) counts as available, as before. */
export function movieState(m: MovieStateFields, progress: number | null | undefined): MovieState {
  if (m.hasFile) return 'downloaded';
  if (progress != null) return 'downloading';
  if (!m.monitored) return 'unmonitored';
  return m.isAvailable === false ? 'unreleased' : 'missing';
}
