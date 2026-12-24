import { effect, inject, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, ParamMap, Router } from '@angular/router';

/** Marks the navigations made here, to tell them from the user's. */
const OWN_NAVIGATION = 'list-url-state';

/** A list's filters as query params. `null` leaves a param out of the URL, for values at their default. */
export type ListParams<K extends string> = Record<K, string | null>;

/**
 * Keeps a list's filters in the URL, so going back to the list, reloading it or sharing the link shows the same results.
 * `read` applies the URL to the list (now, and whenever a link or the history changes it); `write` returns the current
 * filters and may read signals. Filter changes replace the history entry: Back leaves the list instead of undoing them.
 * Call it in an injection context.
 */
export function syncListUrl<K extends string>(keys: readonly K[], read: (params: ParamMap) => void, write: () => ListParams<K>): void {
  const router = inject(Router);
  const route = inject(ActivatedRoute);
  const same = (value: (key: K) => string | null) => JSON.stringify(keys.map(value));

  let known = same(k => route.snapshot.queryParamMap.get(k));
  read(route.snapshot.queryParamMap);

  route.queryParamMap.pipe(takeUntilDestroyed()).subscribe(params => {
    const next = same(k => params.get(k));
    if (next === known) return; // Our own change coming back.
    known = next;
    read(params);
  });

  effect(() => {
    const params = write();
    // Navigating now would cancel the user's own navigation (e.g. to a title, right after typing). Runs again when it ends.
    const navigation = router.currentNavigation();
    if (navigation && navigation.extras.info !== OWN_NAVIGATION) return;
    const next = same(k => params[k]);
    if (next === known) return;
    known = next;
    untracked(() => void router.navigate([], {
      relativeTo: route, queryParams: params, queryParamsHandling: 'merge', replaceUrl: true, info: OWN_NAVIGATION,
    }));
  });
}
