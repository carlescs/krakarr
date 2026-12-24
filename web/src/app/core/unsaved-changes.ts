import { DestroyRef, Injectable, WritableSignal, inject, signal } from '@angular/core';
import { CanDeactivateFn } from '@angular/router';
import { Auth } from './auth';
import { Dialogs } from './dialogs';
import { SETTINGS_SECTIONS, SettingsTab, settingsSectionOf, settingsTitle } from './settings-nav';

interface Tracked {
  section: SettingsTab;
  dirty: () => boolean;
  /** The edits stay in memory while another settings section is open; false when the section's form is rebuilt each time. */
  keptAcrossSections: boolean;
}

/** Which settings sections hold edits that aren't saved, for the marks in the settings menu and the question before leaving. */
@Injectable({ providedIn: 'root' })
export class UnsavedChanges {
  private readonly auth = inject(Auth);
  private readonly dialogs = inject(Dialogs);
  private readonly tracked = new Set<Tracked>();
  private readonly dirtySections = signal<ReadonlySet<SettingsTab>>(new Set());
  /** As of the last `check()`: forms bound to plain objects can't announce their changes. */
  readonly sections = this.dirtySections.asReadonly();

  /** Watches a section until the calling component is destroyed. Call it in an injection context. */
  track(section: SettingsTab, dirty: () => boolean, options: { keptAcrossSections?: boolean } = {}) {
    const entry: Tracked = { section, dirty, keptAcrossSections: options.keptAcrossSections ?? false };
    this.tracked.add(entry);
    inject(DestroyRef).onDestroy(() => {
      this.tracked.delete(entry);
      this.check();
    });
  }

  /** Compares every form with what was saved. The settings page calls it after each edit, and forms after saving. */
  check() {
    const dirty = new Set([...this.tracked].filter(t => t.dirty()).map(t => t.section));
    const current = this.dirtySections();
    if (dirty.size !== current.size || [...dirty].some(id => !current.has(id))) this.dirtySections.set(dirty);
  }

  /** Asks before going to `url` when that would lose edits. */
  async confirmLeave(url: string): Promise<boolean> {
    if (!this.auth.status()?.authenticated) return true; // Signed out: nothing could be saved anymore.
    this.check();
    const next = settingsSectionOf(url)?.id;
    const inSettings = next !== undefined || /^\/settings(?:[/?#]|$)/.test(url);
    const lost = [...this.tracked].filter(t => t.section !== next && !(inSettings && t.keptAcrossSections) && t.dirty()).map(t => t.section);
    if (lost.length === 0) return true;
    const names = SETTINGS_SECTIONS.filter(s => lost.includes(s.id)).map(settingsTitle).join(', ');
    return this.dialogs.confirm(`Your changes in ${names} haven't been saved. Leave without saving them?`,
      { title: 'Unsaved changes', okLabel: 'Discard changes', cancelLabel: 'Keep editing', danger: true });
  }
}

/**
 * Keeps a settings section's pop-up editor from losing its edits. `form` is the open editor's form (null while closed), a
 * plain object that may be edited in place. Create it in an injection context.
 */
export class EditorGuard<T extends object> {
  private readonly dialogs = inject(Dialogs);
  private readonly unsaved = inject(UnsavedChanges);
  private readonly saved = new SavedValues<{ form: T }>();

  constructor(section: SettingsTab, private readonly form: WritableSignal<T | null>) {
    this.unsaved.track(section, () => this.dirty());
  }

  /** Opens the editor on `value`, which counts as saved until it is edited. */
  open(value: T) {
    this.saved.set('form', value);
    this.form.set(value);
  }

  /** Closes the editor (Cancel, ✕, Escape or a click outside), asking first when that would lose edits. */
  async close() {
    if (this.dirty() && !(await this.dialogs.confirm('Your changes haven\'t been saved. Close without saving them?',
      { title: 'Unsaved changes', okLabel: 'Discard changes', cancelLabel: 'Keep editing', danger: true }))) return;
    this.form.set(null);
    this.unsaved.check();
  }

  private dirty() { return this.form() !== null && this.saved.changed('form', this.form()); }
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
