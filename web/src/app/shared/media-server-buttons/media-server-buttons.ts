import { Component, input } from '@angular/core';
import { MediaServerLink } from '../../core/models';

/** A button per media server that has the title, opening its page there. */
@Component({
  selector: 'kr-media-server-buttons',
  templateUrl: './media-server-buttons.html',
  styleUrl: './media-server-buttons.scss',
  host: { class: 'contents' },
})
export class MediaServerButtons {
  readonly links = input.required<readonly MediaServerLink[]>();
  /** Just says "Play" when there is one server. */
  readonly short = input(false);
}
