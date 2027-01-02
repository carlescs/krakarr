import { Component, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { PathMapping, PluginField } from '../../core/models';

/** Inputs for the settings a plugin declares. They edit `values` in place, by the key of each field. */
@Component({
  selector: 'kr-plugin-fields',
  imports: [FormsModule],
  templateUrl: './plugin-fields.html',
  styleUrl: './plugin-fields.scss',
  host: { class: 'grid grid-cols-1 gap-3 sm:grid-cols-2' },
})
export class PluginFields {
  readonly fields = input.required<readonly PluginField[]>();
  readonly values = input.required<Record<string, unknown>>();
  /** Starts the id of every input, so that several forms fit on a page. */
  readonly idPrefix = input.required<string>();

  /** What the server returns for a stored secret (`Secrets.Mask`); there is nothing to reveal until it is replaced. */
  protected readonly secretMask = '********';
  private readonly revealed = signal<ReadonlySet<string>>(new Set());

  protected isRevealed(key: string) { return this.revealed().has(key); }

  protected toggle(key: string) {
    this.revealed.update(s => {
      const next = new Set(s);
      if (!next.delete(key)) next.add(key);
      return next;
    });
  }

  protected mappings(key: string) { return (this.values()[key] ?? []) as PathMapping[]; }
  protected addMapping(key: string) { this.values()[key] = [...this.mappings(key), { from: '', to: '' }]; }
  protected removeMapping(key: string, index: number) { this.values()[key] = this.mappings(key).filter((_, i) => i !== index); }
}
