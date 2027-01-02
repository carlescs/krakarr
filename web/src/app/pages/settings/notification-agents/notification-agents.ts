import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { Dialogs } from '../../../core/dialogs';
import { NotificationAgent, NotificationAgentType, NotificationEvent, NotificationTestResult } from '../../../core/models';
import { Toasts } from '../../../core/toast';
import { EditorGuard } from '../../../core/unsaved-changes';
import { Modal } from '../../../shared/modal/modal';

interface TypeInfo {
  label: string;
  /** Where to find what the form asks for. */
  hint: string;
  url?: { label: string; placeholder: string };
  token: { label: string; optional?: boolean; placeholder?: string };
}

export const AGENT_TYPES: Record<NotificationAgentType, TypeInfo> = {
  Discord: {
    label: 'Discord', hint: 'In Discord: channel settings → Integrations → Webhooks → New webhook → Copy webhook URL.',
    token: { label: 'Webhook URL', placeholder: 'https://discord.com/api/webhooks/…' },
  },
  Telegram: {
    label: 'Telegram', hint: 'Create a bot with @BotFather, which gives you its token, then send the bot a message or add it to your group or channel.',
    token: { label: 'Bot token', placeholder: '123456:ABC-DEF…' },
  },
  Ntfy: {
    label: 'ntfy', hint: 'Subscribe to the topic in the ntfy app. On the public server anyone who knows a topic can read it, so pick one that is hard to guess.',
    url: { label: 'Server', placeholder: 'https://ntfy.sh' },
    token: { label: 'Access token', optional: true },
  },
  Gotify: {
    label: 'Gotify', hint: 'In Gotify: Apps → Create application, then copy its token.',
    url: { label: 'Server', placeholder: 'https://gotify.example.com' },
    token: { label: 'Application token' },
  },
  Webhook: {
    label: 'Webhook', hint: 'Krakarr sends each event as JSON in a POST request.',
    url: { label: 'URL', placeholder: 'https://example.com/hook' },
    token: { label: 'Authorization header', optional: true, placeholder: 'Bearer …' },
  },
};

export const AGENT_EVENTS: { event: NotificationEvent; label: string }[] = [
  { event: 'Grabbed', label: 'Grabbed' },
  { event: 'Imported', label: 'Imported' },
  { event: 'Upgraded', label: 'Upgraded' },
  { event: 'Failed', label: 'Download failed' },
  { event: 'SubtitleDownloaded', label: 'Subtitle downloaded' },
];

/** Services (Discord, Telegram, ntfy, Gotify, webhooks) that are told about grabs, imports, upgrades and failures. */
@Component({
  selector: 'kr-notification-agents',
  imports: [FormsModule, Modal],
  templateUrl: './notification-agents.html',
  styleUrl: './notification-agents.scss',
})
export class NotificationAgents implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);

  protected readonly types = AGENT_TYPES;
  protected readonly typeNames = Object.keys(AGENT_TYPES) as NotificationAgentType[];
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

  protected summary(a: NotificationAgent): string {
    return this.events.filter(e => a.events.includes(e.event)).map(e => e.label).join(', ') || 'No events';
  }

  protected edit(a: NotificationAgent | null) {
    this.testResult.set(null);
    this.editor.open(a ? structuredClone(a) : {
      id: 0, name: 'Discord', type: 'Discord', enabled: true, events: ['Imported', 'Upgraded', 'Failed'],
      settings: { url: null, token: null, chatId: null, topic: null },
    });
  }

  /** Another service needs its own address and token; the name follows unless the user wrote one. */
  protected typeChanged(a: NotificationAgent, type: NotificationAgentType) {
    this.testResult.set(null);
    const named = a.name.trim() !== '' && a.name !== this.types[a.type].label;
    this.form.set({ ...a, type, name: named ? a.name : this.types[type].label, settings: { url: null, token: null, chatId: null, topic: null } });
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

  private async reload() { this.agents.set(await this.api.notificationAgents()); }
}
