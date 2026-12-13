import { Component, computed, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';

/**
 * What the header needs of a `TableSort`, whatever its row and column key types. The template passes `krSort` as the
 * key, so it must name one of the table's columns.
 */
export interface SortControl {
  state(): { key: string | null; desc: boolean };
  toggle(key: string): void;
  ariaSort(key: string): 'ascending' | 'descending' | 'none';
}

/**
 * A sortable table header: `<th krSort="size" [krSortBy]="sort">Size</th>`. The label becomes a button that sorts
 * the table by that column, with an arrow for the current direction and `aria-sort` on the header cell.
 * With `krSortDisabled` it shows the plain label (e.g. while the rows are grouped).
 */
@Component({
  selector: 'th[krSort]',
  imports: [NgTemplateOutlet],
  host: { '[attr.aria-sort]': 'disabled() ? null : sort().ariaSort(key())' },
  templateUrl: './sort-header.html',
  styleUrl: './sort-header.scss',
})
export class SortHeader {
  readonly key = input.required<string>({ alias: 'krSort' });
  readonly sort = input.required<SortControl>({ alias: 'krSortBy' });
  readonly disabled = input(false, { alias: 'krSortDisabled' });

  protected readonly direction = computed(() => {
    if (this.disabled()) return null;
    const s = this.sort().state();
    return s.key !== this.key() ? null : s.desc ? '↓' : '↑';
  });
}
