import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Events } from '../../../core/events';
import { DashboardStats, RootFolder } from '../../../core/models';

export interface Need { id: string; text: string; link: string; action: string; }

const count = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

/** Dashboard panel with what is stuck until the user does something about it. */
@Component({
  selector: 'kr-needs-you',
  imports: [RouterLink],
  templateUrl: './needs-you.html',
  styleUrl: './needs-you.scss',
  host: { class: 'block' },
})
export class NeedsYou {
  private readonly downloads = inject(Events).downloads;
  readonly stats = input.required<DashboardStats>();
  readonly rootFolders = input<RootFolder[]>([]);

  private readonly failed = computed(() => this.downloads().reduce((n, d) => n + (d.state === 'Error' ? 1 : 0), 0));
  protected readonly needs = computed<Need[]>(() => {
    const { activity, requests } = this.stats();
    const needs: Need[] = this.rootFolders().filter(f => !f.accessible)
      .map(f => ({ id: f.path, text: `${f.path} can’t be reached`, link: '/settings/libraries', action: 'Check the folder' }));
    if (this.failed() > 0) needs.push({ id: 'failed', text: `${count(this.failed(), 'download', 'downloads')} stopped with an error`, link: '/downloads', action: 'See why' });
    if (activity.importIssues > 0) needs.push({ id: 'imports', text: `${count(activity.importIssues, 'download', 'downloads')} couldn’t be imported`, link: '/downloads', action: 'Sort it out' });
    if (requests.pending > 0) needs.push({ id: 'requests', text: `${count(requests.pending, 'request waits', 'requests wait')} for approval`, link: '/requests', action: 'Review' });
    return needs;
  });
}
