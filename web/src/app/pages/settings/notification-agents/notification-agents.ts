import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { Dialogs } from '../../../core/dialogs';
import { NotificationAgent, NotificationEvent, NotificationService, NotificationTestResult } from '../../../core/models';
import { Toasts } from '../../../core/toast';
import { EditorGuard } from '../../../core/unsaved-changes';
import { Modal } from '../../../shared/modal/modal';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';
import { Plugins } from '../../../shared/plugins/plugins';

export const AGENT_EVENTS: { event: NotificationEvent; label: string }[] = [
  { event: 'Grabbed', label: 'Grabbed' },
  { event: 'Imported', label: 'Imported' },
  { event: 'Upgraded', label: 'Upgraded' },
  { event: 'Failed', label: 'Download failed' },
  { event: 'SubtitleDownloaded', label: 'Subtitle downloaded' },
];

/** Services (Discord, Telegram, ntfy… each from a plugin) that are told about grabs, imports, upgrades and failures. */
@Component({
  selector: 'kr-notification-agents',
  imports: [FormsModule, Modal, PluginFields, Plugins],
  templateUrl: './notification-agents.html',
  styleUrl: './notification-agents.scss',
})
export class NotificationAgents implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);

  protected readonly services = signal<NotificationService[]>([]);
  protected readonly events = AGENT_EVENTS;
  protected readonly agents = signal<NotificationAgent[]>([]);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly form = signal<NotificationAgent | null>(null);
  protected readonly testResult = signal<NotificationTestResult | null>(null);
  protected readonly editor = new EditorGuard('notifications', this.form);

  async ngOnInit() {
    try {
      await this.reload();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.loading.set(false);
    }
  }

  /** Undefined while the service's plugin isn't loaded. */
  protected service(type: string) { return this.services().find(s => s.name === type); }

  protected summary(a: NotificationAgent): string {
    return this.events.filter(e => a.events.includes(e.event)).map(e => e.label).join(', ') || 'No events';
  }

  protected edit(a: NotificationAgent | null) {
    this.testResult.set(null);
    const first = this.services()[0];
    if (!a && !first) return;
    this.editor.open(a ? structuredClone(a) : {
      id: 0, name: first.displayName, type: first.name, enabled: true, events: ['Imported', 'Upgraded', 'Failed'], settings: {},
    });
  }

  /** Another service needs its own address and token; the name follows unless the user wrote one. */
  protected typeChanged(a: NotificationAgent, type: string) {
    this.testResult.set(null);
    const named = a.name.trim() !== '' && a.name !== this.service(a.type)?.displayName;
    this.form.set({ ...a, type, name: named ? a.name : this.service(type)?.displayName ?? type, settings: {} });
  }

  protected toggle(a: NotificationAgent, event: NotificationEvent, on: boolean) {
    this.form.set({ ...a, events: on ? [...a.events, event] : a.events.filter(e => e !== event) });
  }

  protected async test(a: NotificationAgent) {
    await this.run(async () => {
      this.testResult.set(null);
      this.testResult.set(await this.api.testNotificationAgent(a));
    });
  }

  protected async save(a: NotificationAgent) {
    await this.run(async () => {
      await this.api.saveNotificationAgent(a);
      this.form.set(null);
      await this.reload();
      this.toasts.success('Notification saved');
    });
  }

  protected async remove(a: NotificationAgent) {
    if (!(await this.dialogs.confirm(`Delete ${a.name}? It will no longer be notified.`, { okLabel: 'Delete', danger: true }))) return;
    await this.run(async () => {
      await this.api.deleteNotificationAgent(a.id);
      this.form.set(null);
      await this.reload();
    });
  }

  private async run(work: () => Promise<void>) {
    this.busy.set(true);
    try {
      await work();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  /** Plugins were loaded or unloaded: other services to choose from, and other settings that can be shown. */
  protected async pluginsChanged() {
    try {
      await this.reload();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  private async reload() {
    const [services, agents] = await Promise.all([this.api.notificationServices(), this.api.notificationAgents()]);
    this.services.set(services);
    this.agents.set(agents);
  }
}
