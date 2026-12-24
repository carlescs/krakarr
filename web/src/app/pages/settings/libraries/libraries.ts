import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { BytesPipe } from '../../../core/format';
import { LIBRARY_ICONS, Libraries, libraryIconPath } from '../../../core/libraries';
import { Library, MediaType, MonitorMode, QualityProfile, RootFolder, SaveLibrary } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Toasts } from '../../../core/toast';
import { EditorGuard } from '../../../core/unsaved-changes';
import { FolderBrowser } from '../../../shared/folder-browser/folder-browser';
import { Modal } from '../../../shared/modal/modal';

/**
 * The library editor: an existing library (`id`) or a new one, which may come with its first root folder.
 * `categories` is the text of the extra categories field ("5070, 5080").
 */
interface LibraryForm extends Omit<SaveLibrary, 'searchCategories'> { id: number | null; folder: string; categories: string; itemCount: number; }

/** Starting points for a new library: nothing but settings, which stay editable. */
interface LibraryPreset { label: string; form: Pick<LibraryForm, 'name' | 'mediaType' | 'icon' | 'defaultNumbering' | 'categories'>; }

export const LIBRARY_PRESETS: readonly LibraryPreset[] = [
  { label: 'Anime', form: { name: 'Anime', mediaType: 'Series', icon: 'torii', defaultNumbering: 'Absolute', categories: '5070' } },
  { label: 'Anime movies', form: { name: 'Anime movies', mediaType: 'Movie', icon: 'torii', defaultNumbering: 'Standard', categories: '' } },
  { label: 'Kids', form: { name: 'Kids', mediaType: 'Movie', icon: 'face-smile', defaultNumbering: 'Standard', categories: '' } },
  { label: 'Documentaries', form: { name: 'Documentaries', mediaType: 'Movie', icon: 'academic-cap', defaultNumbering: 'Standard', categories: '' } },
];

/** "5070, 5080" → [5070, 5080]; anything that isn't a positive number is dropped. */
export function parseCategories(text: string): number[] {
  return [...new Set(text.split(/[\s,;]+/).map(Number).filter(n => Number.isInteger(n) && n > 0))];
}

/** Settings → Libraries: the navigation's library sections, with their icon, root folders and defaults. */
@Component({
  selector: 'kr-library-settings',
  imports: [FormsModule, BytesPipe, Modal, FolderBrowser],
  templateUrl: './libraries.html',
  styleUrl: './libraries.scss',
})
export class LibrarySettings implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly service = inject(Libraries);

  protected readonly icons = LIBRARY_ICONS;
  protected readonly iconPath = libraryIconPath;
  protected readonly presets = LIBRARY_PRESETS;
  protected readonly monitorModes: { id: MonitorMode; label: string }[] = [
    { id: 'All', label: 'All episodes' },
    { id: 'Future', label: 'Future episodes' },
    { id: 'Missing', label: 'Missing episodes' },
    { id: 'FirstSeason', label: 'First season' },
    { id: 'LatestSeason', label: 'Latest season' },
    { id: 'None', label: 'None' },
  ];

  protected readonly libraries = signal<Library[]>([]);
  protected readonly folders = signal<RootFolder[]>([]);
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly loaded = signal(false);
  protected readonly form = signal<LibraryForm | null>(null);
  protected readonly editor = new EditorGuard('libraries', this.form);
  protected readonly saving = signal(false);
  /** Library a root folder is being added to (the folder browser is open), or 'form' for the editor's folder. */
  protected readonly browsing = signal<Library | 'form' | null>(null);
  protected readonly foldersOf = computed(() => {
    const byLibrary = new Map<number, RootFolder[]>();
    for (const f of this.folders()) byLibrary.set(f.libraryId, [...(byLibrary.get(f.libraryId) ?? []), f]);
    return byLibrary;
  });

  async ngOnInit() {
    try {
      await this.reload();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  private async reload() {
    const [libraries, folders, profiles] = await Promise.all([this.api.libraries(), this.api.rootFolders(), this.api.qualityProfiles()]);
    this.libraries.set(libraries);
    this.folders.set(folders);
    this.profiles.set(profiles);
    this.loaded.set(true);
  }

  /** Reloads this tab and the navigation after a change. */
  private async changed() {
    await Promise.all([this.reload(), this.service.refresh().catch(() => [])]);
  }

  protected typeLabel(type: MediaType) { return type === 'Series' ? 'Series' : 'Movies'; }

  protected profileName(id: number | null) { return this.profiles().find(p => p.id === id)?.name ?? null; }

  protected create(preset?: LibraryPreset) {
    this.editor.open({
      id: null, folder: '', defaultQualityProfileId: null, defaultMonitor: 'All', itemCount: 0,
      ...(preset?.form ?? { name: '', mediaType: 'Series', icon: 'tv', defaultNumbering: 'Standard', categories: '' }),
    });
  }

  protected edit(l: Library) {
    this.editor.open({
      id: l.id, name: l.name, mediaType: l.mediaType, icon: l.icon, defaultNumbering: l.defaultNumbering, categories: l.searchCategories.join(', '),
      defaultQualityProfileId: l.defaultQualityProfileId, defaultMonitor: l.defaultMonitor, folder: '', itemCount: l.itemCount,
    });
  }

  protected patch(changes: Partial<LibraryForm>) {
    this.form.update(f => (f ? { ...f, ...changes } : f));
  }

  async save(f: LibraryForm) {
    this.saving.set(true);
    try {
      const series = f.mediaType === 'Series';
      const body: SaveLibrary = {
        name: f.name.trim(), mediaType: f.mediaType, icon: f.icon, defaultNumbering: series ? f.defaultNumbering : 'Standard',
        searchCategories: parseCategories(f.categories), defaultQualityProfileId: f.defaultQualityProfileId, defaultMonitor: series ? f.defaultMonitor : 'All',
      };
      const saved = f.id === null ? await this.api.addLibrary(body) : await this.api.updateLibrary(f.id, body);
      this.form.set(null);
      if (f.id === null && f.folder.trim()) {
        try {
          await this.api.addRootFolder(f.folder.trim(), saved.mediaType, saved.id);
        } catch (e) {
          this.toasts.error(`${saved.name} was created, but its folder was not added: ${errorMessage(e)}`);
        }
      }
      this.toasts.success(f.id === null ? `Added ${saved.name}` : `Saved ${saved.name}`);
      await this.changed();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
    }
  }

  async remove(l: Library) {
    if (!(await this.dialogs.confirm(`Delete the library ${l.name}? Its root folders are removed from Krakarr; the files on disk stay.`, { okLabel: 'Delete', danger: true }))) return;
    try {
      await this.api.deleteLibrary(l.id);
      this.toasts.success(`Deleted ${l.name}`);
      await this.changed();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Moves a library one place up (-1) or down (1) in the navigation. */
  async move(l: Library, by: -1 | 1) {
    const ids = this.libraries().map(x => x.id);
    const i = ids.indexOf(l.id);
    const j = i + by;
    if (j < 0 || j >= ids.length) return;
    [ids[i], ids[j]] = [ids[j], ids[i]];
    try {
      this.libraries.set(await this.api.reorderLibraries(ids));
      await this.service.refresh().catch(() => []);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** The folder browser picked a folder: add it to the library, or put it in the editor. */
  async folderPicked(path: string) {
    const target = this.browsing();
    this.browsing.set(null);
    if (target === 'form') {
      this.patch({ folder: path });
      return;
    }
    if (!target) return;
    try {
      await this.api.addRootFolder(path, target.mediaType, target.id);
      await this.changed();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  async removeFolder(folder: RootFolder) {
    if (!(await this.dialogs.confirm(`Remove the root folder ${folder.path}? Titles in it stay in the library; the files on disk stay.`, { okLabel: 'Remove', danger: true }))) return;
    try {
      await this.api.deleteRootFolder(folder.id);
      await this.changed();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Where the folder browser opens: the library's first folder, else the first configured one. */
  protected browseStart(target: Library | 'form'): string {
    if (target === 'form') return this.form()?.folder || this.folders()[0]?.path || '/';
    return this.foldersOf().get(target.id)?.[0]?.path ?? this.folders()[0]?.path ?? '/';
  }
}
