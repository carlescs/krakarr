import { DatePipe } from '@angular/common';
import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { Indexer, IndexerCategory, IndexerStatus, IndexerTestResult, IndexerType, ProwlarrIndexer } from '../../core/models';
import { Languages } from '../../core/languages';
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { CategoryPicker } from '../../shared/category-picker/category-picker';
import { Modal } from '../../shared/modal/modal';
import { PluginFields } from '../../shared/plugin-fields/plugin-fields';
import { Plugins } from '../../shared/plugins/plugins';
import { TableSort } from '../../core/table-sort';
import { SortHeader } from '../../shared/sort-header/sort-header';

const MOVIE_RANGE: [number, number] = [2000, 2999];
const TV_RANGE: [number, number] = [5000, 5999];

/** What most indexers are. */
const USUAL_TYPE = 'torznab';

const blankIndexer = (type: string): Indexer => ({
  id: 0, name: '', type, settings: {}, movieCategories: [2000], tvCategories: [5000],
  enabled: true, enableRss: true, priority: 25, minimumSeeders: 1, defaultLanguage: null,
  seedRatio: null, seedTimeMinutes: null,
});

@Component({
  selector: 'kr-indexers',
  imports: [DatePipe, FormsModule, Modal, CategoryPicker, PluginFields, Plugins, SortHeader],
  templateUrl: './indexers.html',
  styleUrl: './indexers.scss',
})
export class IndexersPage implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  protected readonly languages = inject(Languages);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly indexers = signal<Indexer[]>([]);
  protected readonly types = signal<IndexerType[]>([]);
  /** Indexers that failed their last query, by id; searches skip them until `disabledUntil`. */
  protected readonly failing = signal(new Map<number, IndexerStatus>());
  /** Ticks so "skipped until" turns into "retried on the next search" without a reload. */
  private readonly now = signal(Date.now());
  protected readonly backingOff = computed(() => {
    const now = this.now();
    return new Set([...this.failing().values()].filter(s => Date.parse(s.disabledUntil) > now).map(s => s.indexerId));
  });
  protected readonly sort = new TableSort(this.indexers, {
    name: i => i.name,
    type: i => this.typeName(i),
    url: i => this.address(i),
    priority: i => i.priority,
    status: i => !i.enabled,
  });
  protected readonly form = signal<Indexer | null>(null);
  protected readonly test = signal<IndexerTestResult | null>(null);
  protected readonly testing = signal(false);
  protected readonly saving = signal(false);
  protected readonly categories = signal<IndexerCategory[]>([]);
  protected readonly capsError = signal<string | null>(null);
  protected readonly loadingCaps = signal(false);
  protected readonly prowlarr = signal<{ url: string; apiKey: string } | null>(null);
  protected readonly prowlarrIndexers = signal<ProwlarrIndexer[] | null>(null);
  protected readonly prowlarrSelected = signal<ReadonlySet<number>>(new Set());
  protected readonly prowlarrError = signal<string | null>(null);
  protected readonly prowlarrBusy = signal(false);
  protected readonly movieRange = MOVIE_RANGE;
  protected readonly tvRange = TV_RANGE;

  ngOnInit() {
    this.load();
    this.loadStatus();
    this.events.indexerStatusUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => this.loadStatus());
    const tick = setInterval(() => this.now.set(Date.now()), 30_000);
    this.destroyRef.onDestroy(() => clearInterval(tick));
    this.languages.load().catch(() => { /* Optional catalogue: until it loads, codes show instead of names; the next load retries. */ });
  }

  protected async load() {
    try {
      const [types, indexers] = await Promise.all([this.api.indexerTypes(), this.api.indexers()]);
      this.types.set(types);
      this.indexers.set(indexers);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Undefined while the type's plugin isn't loaded. */
  protected type(name: string) { return this.types().find(t => t.name === name); }
  protected typeName(i: Indexer) { return this.type(i.type)?.displayName ?? i.type; }

  /** Where the indexer is; empty when its type doesn't ask for an address or isn't loaded. */
  protected address(i: Indexer) {
    const key = this.type(i.type)?.fields.find(f => f.type === 'Url')?.key ?? '';
    const address = i.settings[key];
    return typeof address === 'string' ? address : '';
  }

  /** Everything the type needs was entered, so it can be asked for its categories. */
  protected isComplete(f: Indexer) { return this.type(f.type)?.fields.every(x => !x.required || f.settings[x.key]) ?? false; }

  /** Another type asks for other settings. */
  protected typeChanged(f: Indexer, type: string) {
    this.reset();
    this.form.set({ ...f, type, settings: {} });
  }

  private reset() {
    this.test.set(null);
    this.categories.set([]);
    this.capsError.set(null);
  }

  private async loadStatus() {
    try {
      this.failing.set(new Map((await this.api.indexerStatus()).map(s => [s.indexerId, s])));
    } catch {
      // The table still works without it.
    }
  }

  protected failureTitle(s: IndexerStatus) {
    return `Failed ${s.failures} time${s.failures === 1 ? '' : 's'} in a row: ${s.lastError}. A successful test or search clears this.`;
  }

  protected parseCats(v: string) { return v.split(',').map(s => parseInt(s.trim(), 10)).filter(n => !Number.isNaN(n)); }

  edit(i: Indexer | null) {
    this.reset();
    const usual = this.type(USUAL_TYPE) ?? this.types()[0];
    if (!i && !usual) return;
    const form = i ? { ...structuredClone(i), defaultLanguage: i.defaultLanguage ?? null } : blankIndexer(usual.name);
    this.form.set(form);
    if (this.type(form.type) && i) void this.loadCategories(form);
  }

  async loadCategories(f: Indexer) {
    this.loadingCaps.set(true);
    this.capsError.set(null);
    try {
      const result = await this.api.indexerCapabilities(f);
      if (result.success && result.capabilities) this.applyCategories(f, result.capabilities.categories);
      else this.capsError.set(result.message ?? 'Unknown error');
    } catch (e) {
      this.capsError.set(errorMessage(e));
    } finally {
      this.loadingCaps.set(false);
    }
  }

  /** Shows the indexer's categories; if none of the current selection exists there, picks the standard ones it offers. */
  private applyCategories(f: Indexer, categories: IndexerCategory[]) {
    this.categories.set(categories);
    const known = new Set(categories.map(c => c.id));
    const suggest = ([min, max]: [number, number]) => {
      const inRange = categories.filter(c => c.id >= min && c.id <= max);
      const parents = inRange.filter(c => c.parentId == null);
      return (parents.length > 0 ? parents : inRange).map(c => c.id);
    };
    if (categories.length > 0 && !f.movieCategories.some(id => known.has(id))) f.movieCategories = suggest(MOVIE_RANGE);
    if (categories.length > 0 && !f.tvCategories.some(id => known.has(id))) f.tvCategories = suggest(TV_RANGE);
    this.form.set({ ...f });
  }

  async runTest(f: Indexer) {
    this.testing.set(true);
    try {
      const result = await this.api.testIndexer(f);
      this.test.set(result);
      if (result.success && result.capabilities) this.applyCategories(f, result.capabilities.categories);
      if (result.success && f.id) void this.loadStatus(); // a successful test ends the indexer's backoff
    }
    catch (e) { this.test.set({ success: false, message: errorMessage(e) }); }
    finally { this.testing.set(false); }
  }

  async save(f: Indexer) {
    this.saving.set(true);
    try {
      await this.api.saveIndexer(f);
      this.toasts.success(`Saved ${f.name}`);
      this.form.set(null);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
    }
  }

  async remove(f: Indexer) {
    if (!(await this.dialogs.confirm(`Delete indexer ${f.name}?`, { okLabel: 'Delete', danger: true }))) return;
    await this.api.deleteIndexer(f.id);
    this.form.set(null);
    await this.load();
  }

  openProwlarr() {
    this.prowlarr.set({ url: '', apiKey: '' });
    this.prowlarrIndexers.set(null);
    this.prowlarrSelected.set(new Set());
    this.prowlarrError.set(null);
  }

  /** Lists Prowlarr's indexers; the supported ones not imported yet start selected. */
  async connectProwlarr(p: { url: string; apiKey: string }) {
    this.prowlarrBusy.set(true);
    this.prowlarrError.set(null);
    try {
      const result = await this.api.prowlarrIndexers(p.url, p.apiKey);
      if (!result.success) {
        this.prowlarrIndexers.set(null);
        this.prowlarrError.set(result.message ?? 'Unknown error');
        return;
      }
      this.prowlarrIndexers.set(result.indexers);
      this.prowlarrSelected.set(new Set(result.indexers.filter(i => i.supported && !i.existingId).map(i => i.id)));
    } catch (e) {
      this.prowlarrError.set(errorMessage(e));
    } finally {
      this.prowlarrBusy.set(false);
    }
  }

  toggleProwlarr(id: number, on: boolean) {
    const next = new Set(this.prowlarrSelected());
    if (on) next.add(id); else next.delete(id);
    this.prowlarrSelected.set(next);
  }

  async importProwlarr(p: { url: string; apiKey: string }) {
    this.prowlarrBusy.set(true);
    try {
      const result = await this.api.importProwlarrIndexers(p.url, p.apiKey, [...this.prowlarrSelected()]);
      const parts = [`${result.added} added`];
      if (result.updated > 0) parts.push(`${result.updated} updated`);
      this.toasts.success(`Prowlarr import: ${parts.join(', ')}`);
      this.prowlarr.set(null);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.prowlarrBusy.set(false);
    }
  }
}
