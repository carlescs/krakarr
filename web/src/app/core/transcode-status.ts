import { TranscodeJobStatus } from './models';

const STATUS_CLASS: Record<TranscodeJobStatus, string> = {
  Queued: 'bg-slate-500/15 text-slate-300',
  Running: 'bg-accent-500/15 text-accent-300',
  Succeeded: 'bg-emerald-500/15 text-emerald-300',
  Failed: 'bg-rose-500/15 text-rose-300',
  Skipped: 'bg-amber-500/15 text-amber-300',
  Cancelled: 'bg-slate-500/15 text-slate-400',
};

/** The badge colours of a re-encoding job's status. */
export function transcodeStatusClass(status: TranscodeJobStatus): string { return STATUS_CLASS[status]; }

/** A re-encoding job's status as shown to people ("Done", "Not worth it", …). */
export function transcodeStatusLabel(status: TranscodeJobStatus): string {
  if (status === 'Succeeded') return 'Done';
  return status === 'Skipped' ? 'Not worth it' : status;
}
