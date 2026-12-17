import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Dialogs } from './dialogs';

describe('Dialogs', () => {
  it('answers a confirmation and shows queued dialogs one after the other', async () => {
    const dialogs = TestBed.inject(Dialogs);
    const first = dialogs.confirm('Delete it?');
    const second = dialogs.prompt('Name', { value: 'Old' });
    expect(dialogs.current()?.message).toBe('Delete it?');

    dialogs.close(true);
    expect(await first).toBe(true);
    expect(dialogs.current()?.message).toBe('Name');

    dialogs.close(true, 'New');
    expect(await second).toBe('New');
    expect(dialogs.current()).toBeNull();
  });

  it('resolves false or null when cancelled', async () => {
    const dialogs = TestBed.inject(Dialogs);
    const confirmed = dialogs.confirm('Sure?');
    dialogs.close(false);
    expect(await confirmed).toBe(false);

    const named = dialogs.prompt('Name');
    dialogs.close(false, 'ignored');
    expect(await named).toBeNull();

    const alerted = dialogs.alert('Done');
    dialogs.close(false);
    await expect(alerted).resolves.toBeUndefined();
  });
});
