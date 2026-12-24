import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { CanDeactivateFn } from '@angular/router';
import { Auth } from './auth';
import { Dialogs } from './dialogs';
import { SETTINGS_SECTIONS, SettingsTab, settingsSectionOf, settingsTitle } from './settings-nav';

interface Tracked {
  dirty: () => boolean;
  /** The edits stay in memory while another settings section is open; false when the section's form is rebuilt each time. */
  keptAcrossSections: boolean;
}

/** Which settings sections hold edits that aren't saved, for the marks in the settings menu and the question before leaving. */
@Injectable({ providedIn: 'root' })
export class UnsavedChanges {
  private readonly auth = inject(Auth);
  private readonly dialogs = inject(Dialogs);
  private readonly tracked = new Map<SettingsTab, Tracked>();
  private readonly dirtySections = signal<ReadonlySet<SettingsTab>>(new Set());
  /** As of the last `check()`: forms bound to plain objects can't announce their changes. */
  readonly sections = this.dirtySections.asReadonly();

  /** Watches a section until the calling component is destroyed. Call it in an injection context. */
  track(section: SettingsTab, dirty: () => boolean, options: { keptAcrossSections?: boolean } = {}) {
    const entry: Tracked = { dirty, keptAcrossSections: options.keptAcrossSections ?? false };
    this.tracked.set(section, entry);
    inject(DestroyRef).onDestroy(() => {
      if (this.tracked.get(section) !== entry) return;
      this.tracked.delete(section);
      this.check();
    });
  }

  /** Compares every form with what was saved. The settings page calls it after each edit, and forms after saving. */
  check() {
    const dirty = [...this.tracked].filter(([, t]) => t.dirty()).map(([id]) => id);
    const current = this.dirtySections();
    if (dirty.length !== current.size || dirty.some(id => !current.has(id))) this.dirtySections.set(new Set(dirty));
  }

  /** Asks before going to `url` when that would lose edits. */
  async confirmLeave(url: string): Promise<boolean> {
    if (!this.auth.status()?.authenticated) return true; // Signed out: nothing could be saved anymore.
    this.check();
    const next = settingsSectionOf(url)?.id;
    const inSettings = next !== undefined || /^\/settings(?:[/?#]|$)/.test(url);
    const lost = [...this.sections()].filter(id => id !== next && !(inSettings && this.tracked.get(id)?.keptAcrossSections));
    if (lost.length === 0) return true;
    const names = SETTINGS_SECTIONS.filter(s => lost.includes(s.id)).map(settingsTitle).join(', ');
    return this.dialogs.confirm(`Your changes in ${names} haven't been saved. Leave without saving them?`,
      { title: 'Unsaved changes', okLabel: 'Discard changes', cancelLabel: 'Keep editing', danger: true });
  }
}

export const unsavedChangesGuard: CanDeactivateFn<unknown> = (_component, _route, _state, next) =>
  inject(UnsavedChanges).confirmLeave(next.url);

/** The last saved values of a form's parts, to tell whether they were edited and to put them back. */
export class SavedValues<T extends object> {
  private readonly saved = new Map<keyof T, { value: unknown; key: string }>();

  /** Remembers `value` as saved. */
  set<K extends keyof T>(part: K, value: T[K]) {
    this.saved.set(part, { value: structuredClone(value), key: comparable(value) });
  }

  /** A copy of the saved value, or undefined before it was loaded. */
  get<K extends keyof T>(part: K): T[K] | undefined {
    return structuredClone(this.saved.get(part)?.value) as T[K] | undefined;
  }

  /** False until the saved value is known. */
  changed<K extends keyof T>(part: K, value: T[K] | null | undefined): boolean {
    const saved = this.saved.get(part);
    return saved !== undefined && saved.key !== comparable(value);
  }
}

/** JSON with sorted keys, where a cleared text field ('') counts as one never filled in (null or missing). */
function comparable(value: unknown): string {
  return JSON.stringify(value, (_key, v: unknown) => {
    if (v === null || v === '') return undefined;
    if (typeof v !== 'object' || Array.isArray(v)) return v;
    return Object.fromEntries(Object.entries(v as object).sort(([a], [b]) => (a < b ? -1 : 1)));
  }) ?? '';
}
