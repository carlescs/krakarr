/** Path of the Find titles page. */
export const FIND_TITLES = '/discover/search';

/** Whether a key press asks for Find titles: Ctrl+K or ⌘K anywhere, or `/` unless the user is typing or in a dialog. */
export function isFindShortcut(event: KeyboardEvent): boolean {
  if (event.defaultPrevented || event.altKey || event.repeat) return false;
  if (event.ctrlKey || event.metaKey) return !event.shiftKey && event.key.toLowerCase() === 'k' && !dialogOpen();
  if (event.key !== '/' || dialogOpen()) return false; // Shift is fine: many keyboards need it to type "/".
  const target = event.target;
  return !(target instanceof HTMLElement && (target.isContentEditable || target.closest('input, textarea, select')));
}

function dialogOpen(): boolean {
  return document.querySelector('[role="dialog"], [role="alertdialog"], dialog[open]') !== null;
}
