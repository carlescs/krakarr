import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';

/** Any address the app doesn't know. */
@Component({
  selector: 'kr-not-found',
  imports: [RouterLink],
  templateUrl: './not-found.html',
  styleUrl: './not-found.scss',
})
export class NotFoundPage {}
