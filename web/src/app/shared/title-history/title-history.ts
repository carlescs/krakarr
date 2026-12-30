import { Component, input } from '@angular/core';
import { AgoPipe } from '../../core/format';
import { HistoryItem } from '../../core/models';

/** What happened to a title (grabs, imports, deletions…), collapsed until opened. */
@Component({
  selector: 'kr-title-history',
  imports: [AgoPipe],
  templateUrl: './title-history.html',
  styleUrl: './title-history.scss',
})
export class TitleHistory {
  readonly items = input.required<HistoryItem[]>();
}
