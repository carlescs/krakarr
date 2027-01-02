/** The sections of the Settings page, in the order and groups the sidebar's settings menu lists them. */
export type SettingsTab =
  | 'media' | 'libraries' | 'profiles' | 'formats'
  | 'reencoding' | 'reencoding-rules' | 'encoders'
  | 'downloads' | 'subtitles' | 'metadata' | 'media-servers' | 'notifications'
  | 'users' | 'health' | 'tasks' | 'backups' | 'database' | 'telemetry' | 'general';

export interface SettingsSection { id: SettingsTab; label: string; }
export interface SettingsGroup { title: string; sections: SettingsSection[]; }

export const SETTINGS_GROUPS: SettingsGroup[] = [
  {
    title: 'Media', sections: [
      { id: 'media', label: 'Media management' },
      { id: 'libraries', label: 'Libraries' },
      { id: 'profiles', label: 'Quality profiles' },
      { id: 'formats', label: 'Custom formats' },
    ],
  },
  {
    title: 'Re-encoding', sections: [
      { id: 'reencoding', label: 'Options' },
      { id: 'reencoding-rules', label: 'Rules' },
      { id: 'encoders', label: 'Encoders' },
    ],
  },
  {
    title: 'Services', sections: [
      { id: 'downloads', label: 'Download client' },
      { id: 'subtitles', label: 'Subtitles' },
      { id: 'metadata', label: 'Metadata' },
      { id: 'media-servers', label: 'Media servers' },
      { id: 'notifications', label: 'Notifications' },
    ],
  },
  {
    title: 'System', sections: [
      { id: 'users', label: 'Users' },
      { id: 'health', label: 'Health' },
      { id: 'tasks', label: 'Tasks' },
      { id: 'backups', label: 'Backups' },
      { id: 'database', label: 'Database' },
      { id: 'telemetry', label: 'Telemetry' },
      { id: 'general', label: 'General' },
    ],
  },
];

export const SETTINGS_SECTIONS: SettingsSection[] = SETTINGS_GROUPS.flatMap(g => g.sections);

/** The section an /settings/<tab> URL opens, or undefined for another page or an unknown tab. */
export function settingsSectionOf(url: string): SettingsSection | undefined {
  const match = /^\/settings\/([^/?#]+)/.exec(url);
  return match ? SETTINGS_SECTIONS.find(s => s.id === match[1]) : undefined;
}

/** The heading a section shows: re-encoding's sections carry their group's name, since "Options" alone says little. */
export function settingsTitle(section: SettingsSection): string {
  if (section.id === 'reencoding') return 'Re-encoding';
  return section.id === 'reencoding-rules' ? 'Re-encoding rules' : section.label;
}
