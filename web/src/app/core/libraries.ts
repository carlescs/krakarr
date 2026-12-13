import { Injectable, computed, inject, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { Api } from './api';
import { Events } from './events';
import { Library, MediaType, MonitorMode, QualityProfile, RootFolder } from './models';

/** An icon a library can show in the navigation: a 24x24 outline path (Heroicons style) and its name in the picker. */
export interface LibraryIcon { key: string; label: string; path: string; }

/** Icons offered for libraries. Keys are stored on the server, so never rename one; add new ones instead. */
export const LIBRARY_ICONS: readonly LibraryIcon[] = [
  { key: 'film', label: 'Film', path: 'M3.375 19.5h17.25M3.375 19.5A1.125 1.125 0 0 1 2.25 18.375V5.625C2.25 5.004 2.754 4.5 3.375 4.5h17.25c.621 0 1.125.504 1.125 1.125v12.75c0 .621-.504 1.125-1.125 1.125M3.375 19.5h1.5m15.75 0h-1.5M6 4.5v15m12-15v15M2.25 9h3.75m12 0h3.75M2.25 15h3.75m12 0h3.75' },
  { key: 'tv', label: 'TV', path: 'M6 20.25h12m-7.5-3v3m3-3v3m-10.125-3h17.25c.621 0 1.125-.504 1.125-1.125V4.875c0-.621-.504-1.125-1.125-1.125H3.375c-.621 0-1.125.504-1.125 1.125v11.25c0 .621.504 1.125 1.125 1.125Z' },
  { key: 'torii', label: 'Torii', path: 'M3 4.5c4.5 1.5 13.5 1.5 18 0M4.5 9h15M7 6.2v14.3M17 6.2v14.3M12 6.75V9' },
  { key: 'star', label: 'Star', path: 'M11.48 3.499a.562.562 0 0 1 1.04 0l2.125 5.111a.563.563 0 0 0 .475.345l5.518.442c.499.04.701.663.321.988l-4.204 3.602a.563.563 0 0 0-.182.557l1.285 5.385a.562.562 0 0 1-.84.61l-4.725-2.885a.562.562 0 0 0-.586 0L6.982 20.54a.562.562 0 0 1-.84-.61l1.285-5.386a.562.562 0 0 0-.182-.557l-4.204-3.602a.562.562 0 0 1 .321-.988l5.518-.442a.563.563 0 0 0 .475-.345L11.48 3.5Z' },
  { key: 'face-smile', label: 'Kids', path: 'M15.182 15.182a4.5 4.5 0 0 1-6.364 0M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0ZM9.75 9.75c0 .414-.168.75-.375.75S9 10.164 9 9.75 9.168 9 9.375 9s.375.336.375.75Zm-.375 0h.008v.015h-.008V9.75Zm5.625 0c0 .414-.168.75-.375.75s-.375-.336-.375-.75.168-.75.375-.75.375.336.375.75Zm-.375 0h.008v.015h-.008V9.75Z' },
  { key: 'academic-cap', label: 'Documentaries', path: 'M4.26 10.147a60.438 60.438 0 0 0-.491 6.347A48.62 48.62 0 0 1 12 20.904a48.62 48.62 0 0 1 8.232-4.41 60.46 60.46 0 0 0-.491-6.347m-15.482 0a50.636 50.636 0 0 0-2.658-.813A59.906 59.906 0 0 1 12 3.493a59.903 59.903 0 0 1 10.399 5.84c-.896.248-1.783.52-2.658.814m-15.482 0A50.717 50.717 0 0 1 12 13.489a50.702 50.702 0 0 1 7.74-3.342M6.75 15a.75.75 0 1 0 0-1.5.75.75 0 0 0 0 1.5Zm0 0v-3.675A55.378 55.378 0 0 1 12 8.443m-7.007 11.55A5.981 5.981 0 0 0 6.75 15.75v-1.5' },
  { key: 'musical-note', label: 'Music', path: 'm9 9 10.5-3m0 6.553v3.75a2.25 2.25 0 0 1-1.632 2.163l-1.32.377a1.803 1.803 0 1 1-.99-3.467l2.31-.66a2.25 2.25 0 0 0 1.632-2.163Zm0 0V2.25L9 5.25v10.303m0 0v3.75a2.25 2.25 0 0 1-1.632 2.163l-1.32.377a1.803 1.803 0 0 1-.99-3.467l2.31-.66A2.25 2.25 0 0 0 9 15.553Z' },
  { key: 'video-camera', label: 'Camera', path: 'm15.75 10.5 4.72-4.72a.75.75 0 0 1 1.28.53v11.38a.75.75 0 0 1-1.28.53l-4.72-4.72M4.5 18.75h9a2.25 2.25 0 0 0 2.25-2.25v-9a2.25 2.25 0 0 0-2.25-2.25h-9A2.25 2.25 0 0 0 2.25 7.5v9a2.25 2.25 0 0 0 2.25 2.25Z' },
  { key: 'book-open', label: 'Book', path: 'M12 6.042A8.967 8.967 0 0 0 6 3.75c-1.052 0-2.062.18-3 .512v14.25A8.987 8.987 0 0 1 6 18c2.305 0 4.408.867 6 2.292m0-14.25a8.966 8.966 0 0 1 6-2.292c1.052 0 2.062.18 3 .512v14.25A8.987 8.987 0 0 0 18 18a8.967 8.967 0 0 0-6 2.292m0-14.25v14.25' },
  { key: 'heart', label: 'Heart', path: 'M21 8.25c0-2.485-2.099-4.5-4.688-4.5-1.935 0-3.597 1.126-4.312 2.733-.715-1.607-2.377-2.733-4.313-2.733C5.1 3.75 3 5.765 3 8.25c0 7.22 9 12 9 12s9-4.78 9-12Z' },
  { key: 'globe', label: 'World', path: 'M12 21a9.004 9.004 0 0 0 8.716-6.747M12 21a9.004 9.004 0 0 1-8.716-6.747M12 21c2.485 0 4.5-4.03 4.5-9S14.485 3 12 3m0 18c-2.485 0-4.5-4.03-4.5-9S9.515 3 12 3m0 0a8.997 8.997 0 0 1 7.843 4.582M12 3a8.997 8.997 0 0 0-7.843 4.582m15.686 0A11.953 11.953 0 0 1 12 10.5c-2.998 0-5.74-1.1-7.843-2.918m15.686 0A8.959 8.959 0 0 1 21 12c0 .778-.099 1.533-.284 2.253m0 0A17.919 17.919 0 0 1 12 16.5c-3.162 0-6.133-.815-8.716-2.247m0 0A9.015 9.015 0 0 1 3 12c0-1.605.42-3.113 1.157-4.418' },
  { key: 'rocket', label: 'Sci-fi', path: 'M15.59 14.37a6 6 0 0 1-5.84 7.38v-4.8m5.84-2.58a14.98 14.98 0 0 0 6.16-12.12A14.98 14.98 0 0 0 9.631 8.41m5.96 5.96a14.926 14.926 0 0 1-5.841 2.58m-.119-8.54a6 6 0 0 0-7.381 5.84h4.8m2.581-5.84a14.927 14.927 0 0 0-2.58 5.84m2.699 2.7c-.103.021-.207.041-.311.06a15.09 15.09 0 0 1-2.448-2.448 14.9 14.9 0 0 1 .06-.312m-2.24 2.39a4.493 4.493 0 0 0-1.757 4.306 4.493 4.493 0 0 0 4.306-1.758M16.5 9a1.5 1.5 0 1 1-3 0 1.5 1.5 0 0 1 3 0Z' },
  { key: 'fire', label: 'Fire', path: 'M15.362 5.214A8.252 8.252 0 0 1 12 21 8.25 8.25 0 0 1 6.038 7.047 8.287 8.287 0 0 0 9 9.601a8.983 8.983 0 0 1 3.361-6.867 8.21 8.21 0 0 0 3 2.48Z M12 18a3.75 3.75 0 0 0 .495-7.468 5.99 5.99 0 0 0-1.925 3.547 5.975 5.975 0 0 1-2.133-1.001A3.75 3.75 0 0 0 12 18Z' },
  { key: 'folder', label: 'Folder', path: 'M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-8.69-6.44-2.12-2.12a1.5 1.5 0 0 0-1.061-.44H4.5A2.25 2.25 0 0 0 2.25 6v12a2.25 2.25 0 0 0 2.25 2.25h15A2.25 2.25 0 0 0 21.75 18V9a2.25 2.25 0 0 0-2.25-2.25h-5.379a1.5 1.5 0 0 1-1.06-.44Z' },
];

const ICONS_BY_KEY = new Map(LIBRARY_ICONS.map(i => [i.key, i]));

/** SVG path of a library icon; unknown keys (e.g. from a newer version) fall back to a folder. */
export function libraryIconPath(key: string): string {
  return (ICONS_BY_KEY.get(key) ?? ICONS_BY_KEY.get('folder')!).path;
}

/** Route of a library's list page. */
export function libraryRoute(library: Pick<Library, 'id'>): string {
  return `/library/${library.id}`;
}

/**
 * The libraries (navigation entries such as Movies, Series, Anime), loaded once and refetched when the server says they
 * changed. Also remembers which library of each type was browsed last, so "Add" preselects it.
 */
@Injectable({ providedIn: 'root' })
export class Libraries {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private loading?: Promise<Library[]>;
  private subscription?: Subscription;

  readonly all = signal<Library[]>([]);
  readonly loaded = signal(false);
  readonly movies = computed(() => this.all().filter(l => l.mediaType === 'Movie'));
  readonly series = computed(() => this.all().filter(l => l.mediaType === 'Series'));
  /** Library of each media type shown last, used as the default when adding a title. */
  private readonly lastBrowsed = signal<Partial<Record<MediaType, number>>>({});

  /** Loads the libraries and keeps them current while signed in (called by the shell). */
  start() {
    this.subscription ??= this.events.librariesUpdated.subscribe(() => void this.refresh().catch(() => { /* The list stays as it was until the next change notice. */ }));
    void this.load().catch(() => { /* Retried by the next load: a failed fetch is not cached. */ });
  }

  /** Stops the updates and forgets the libraries (signing out: the next user may see others). */
  stop() {
    this.subscription?.unsubscribe();
    this.subscription = undefined;
    this.all.set([]);
    this.loaded.set(false);
    this.loading = undefined;
    this.lastBrowsed.set({});
  }

  /** The libraries, fetching them the first time. */
  load(): Promise<Library[]> {
    if (this.loaded()) return Promise.resolve(this.all());
    return (this.loading ??= this.refresh());
  }

  async refresh(): Promise<Library[]> {
    try {
      const list = await this.api.libraries();
      this.all.set(list);
      this.loaded.set(true);
      return list;
    } finally {
      this.loading = undefined;
    }
  }

  byId(id: number): Library | undefined {
    return this.all().find(l => l.id === id);
  }

  /** The first library of a type (the built-in one unless reordered): where `/movies` and `/series` lead. */
  first(mediaType: MediaType): Library | undefined {
    return this.all().find(l => l.mediaType === mediaType);
  }

  browsed(library: Library) {
    this.lastBrowsed.update(m => ({ ...m, [library.mediaType]: library.id }));
  }

  /** Library to preselect when adding a title of this type: the one browsed last, else the first. */
  preferred(mediaType: MediaType): Library | undefined {
    const id = this.lastBrowsed()[mediaType];
    return (id !== undefined ? this.byId(id) : undefined) ?? this.first(mediaType);
  }
}

/** What picking a library preselects in an add dialog. */
export interface LibraryDefaults { rootFolder: string; profileId: number; monitor: MonitorMode; }

/**
 * Library, root folder and quality profile choices of an add dialog: the libraries of one media type, the root folders
 * of the chosen one, and the defaults it preselects.
 */
export class LibraryChoice {
  readonly libraries = signal<Library[]>([]);
  readonly profiles = signal<QualityProfile[]>([]);
  readonly libraryId = signal(0);
  private readonly folders = signal<RootFolder[]>([]);
  /** Root folders of the chosen library. */
  readonly rootFolders = computed(() => this.folders().filter(f => f.libraryId === this.libraryId()));

  constructor(private readonly mediaType: MediaType) {}

  /** Loads the choices and picks the library browsed last (else the first); returns its defaults. */
  async load(api: Api, libraries: Libraries): Promise<LibraryDefaults> {
    const [folders, profiles] = await Promise.all([api.rootFolders(), api.qualityProfiles(), libraries.load()]);
    const ofType = folders.filter(f => f.mediaType === this.mediaType);
    this.folders.set(ofType);
    this.profiles.set(profiles);
    this.libraries.set(libraries.all().filter(l => l.mediaType === this.mediaType));
    return this.select(libraries.preferred(this.mediaType)?.id ?? ofType[0]?.libraryId ?? 0);
  }

  /** Picks a library; returns its first root folder, default quality profile and default monitoring. */
  select(id: number): LibraryDefaults {
    this.libraryId.set(id);
    const library = this.libraries().find(l => l.id === id);
    const profiles = this.profiles();
    return {
      rootFolder: this.rootFolders()[0]?.path ?? '',
      profileId: profiles.find(p => p.id === library?.defaultQualityProfileId)?.id ?? profiles[0]?.id ?? 0,
      monitor: library?.defaultMonitor ?? 'All',
    };
  }
}
