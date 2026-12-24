import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Auth } from '../../core/auth';
import { SETTINGS_SECTIONS, SettingsTab, settingsTitle } from '../../core/settings-nav';

/** "Settings → Metadata", linked to that section for admins; anyone else can't open it and reads that an admin can. */
@Component({
  selector: 'kr-settings-link',
  imports: [RouterLink],
  templateUrl: './settings-link.html',
  styleUrl: './settings-link.scss',
})
export class SettingsLink {
  protected readonly auth = inject(Auth);
  readonly section = input.required<SettingsTab>();
  protected readonly label = computed(() => `Settings → ${settingsTitle(SETTINGS_SECTIONS.find(s => s.id === this.section())!)}`);
}
