import { HistoryEventType } from './models';

/** How each kind of history event is shown, in the order of the Activity filter. */
export const HISTORY_EVENTS: Record<HistoryEventType, { label: string; style: string }> = {
  Grabbed: { label: 'Grabbed', style: 'bg-accent-500/15 text-accent-300' },
  DownloadFailed: { label: 'Failed', style: 'bg-rose-500/15 text-rose-300' },
  Imported: { label: 'Imported', style: 'bg-emerald-500/15 text-emerald-300' },
  Renamed: { label: 'Renamed', style: 'bg-slate-500/15 text-slate-300' },
  FileDeleted: { label: 'Deleted', style: 'bg-rose-500/15 text-rose-300' },
  SubtitleDownloaded: { label: 'Subtitle', style: 'bg-violet-500/15 text-violet-300' },
};
