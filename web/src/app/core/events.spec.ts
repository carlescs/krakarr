import { TestBed } from '@angular/core/testing';
import { HubConnectionState } from '@microsoft/signalr';
import { describe, expect, it, vi } from 'vitest';
import { Events } from './events';

describe('Events', () => {
  it('starts a SignalR connection, dispatches hub events, and handles reconnect/close', async () => {
    const handlers = new Map<string, (...args: unknown[]) => void>();
    let onreconnectingCb: (() => void) | undefined;
    let onreconnectedCb: (() => void) | undefined;
    let oncloseCb: (() => void) | undefined;

    const fakeConnection = {
      state: HubConnectionState.Disconnected as HubConnectionState,
      on: vi.fn((name: string, cb: (...args: unknown[]) => void) => { handlers.set(name, cb); }),
      onreconnecting: vi.fn((cb: () => void) => { onreconnectingCb = cb; }),
      onreconnected: vi.fn((cb: () => void) => { onreconnectedCb = cb; }),
      onclose: vi.fn((cb: () => void) => { oncloseCb = cb; }),
      start: vi.fn(async () => { fakeConnection.state = HubConnectionState.Connected; }),
      stop: vi.fn(async () => { fakeConnection.state = HubConnectionState.Disconnected; }),
    };

    TestBed.configureTestingModule({});
    const events = TestBed.inject(Events);
    // Stub private connection creation by spying on HubConnectionBuilder via start()
    // Instead, inject fakeConnection by overriding internal builder path or testing start() failure + handlers
    // Let's test via HubConnectionBuilder prototype spy if possible, or direct start()
    const { HubConnectionBuilder } = await import('@microsoft/signalr');
    const buildSpy = vi.spyOn(HubConnectionBuilder.prototype, 'build').mockReturnValue(fakeConnection as never);

    const seen: string[] = [];
    events.movieUpdated.subscribe(m => seen.push(`movie:${m.id}`));
    events.seriesUpdated.subscribe(s => seen.push(`series:${s.id}`));
    events.subtitlesUpdated.subscribe(s => seen.push(`sub:${s.movieId}`));
    events.commandUpdated.subscribe(c => seen.push(`cmd:${c.name}`));
    events.historyAdded.subscribe(h => seen.push(`hist:${h.id}`));
    events.taskUpdated.subscribe(t => seen.push(`task:${t.name}`));
    events.requestsUpdated.subscribe(() => seen.push('requests'));
    events.notificationsUpdated.subscribe(() => seen.push('notifications'));
    events.backgroundTasksUpdated.subscribe(() => seen.push('bgtasks'));
    events.backgroundTaskProgress.subscribe(p => seen.push(`bgprog:${p.id}`));
    events.healthUpdated.subscribe(() => seen.push('health'));
    events.indexerStatusUpdated.subscribe(() => seen.push('indexer'));
    events.librariesUpdated.subscribe(() => seen.push('libraries'));
    events.transcodeQueueUpdated.subscribe(() => seen.push('tcqueue'));
    events.transcodeProgress.subscribe(p => seen.push(`tcprog:${p.jobId}`));
    events.resynced.subscribe(() => seen.push('resynced'));

    await events.start();
    expect(events.connected()).toBe(true);
    expect(events.settled()).toBe(true);
    expect(seen).toContain('resynced');

    // Calling start() while connected is a no-op
    await events.start();
    expect(fakeConnection.start).toHaveBeenCalledTimes(1);

    // Dispatch every hub event
    handlers.get('downloadsUpdated')?.([{ hash: 'abc' }]);
    expect(events.downloads()).toEqual([{ hash: 'abc' }] as never);
    handlers.get('movieUpdated')?.({ id: 1 });
    handlers.get('seriesUpdated')?.({ id: 2 });
    handlers.get('subtitlesUpdated')?.({ movieId: 3 });
    handlers.get('commandUpdated')?.({ name: 'Scan' });
    handlers.get('historyAdded')?.({ id: 4 });
    handlers.get('taskUpdated')?.({ name: 'Rss' });
    handlers.get('requestsUpdated')?.();
    handlers.get('notificationsUpdated')?.();
    handlers.get('backgroundTasksUpdated')?.();
    handlers.get('backgroundTaskProgress')?.({ id: 'bg1' });
    handlers.get('healthUpdated')?.();
    handlers.get('indexerStatusUpdated')?.();
    handlers.get('librariesUpdated')?.();
    handlers.get('transcodeQueueUpdated')?.();
    handlers.get('transcodeProgress')?.({ jobId: 9 });

    expect(seen).toEqual([
      'resynced', 'movie:1', 'series:2', 'sub:3', 'cmd:Scan', 'hist:4', 'task:Rss',
      'requests', 'notifications', 'bgtasks', 'bgprog:bg1', 'health', 'indexer',
      'libraries', 'tcqueue', 'tcprog:9',
    ]);

    onreconnectingCb?.();
    expect(events.connected()).toBe(false);

    onreconnectedCb?.();
    expect(events.connected()).toBe(true);

    fakeConnection.state = HubConnectionState.Disconnected;
    oncloseCb?.();
    expect(events.connected()).toBe(false);

    await events.stop();
    expect(fakeConnection.stop).toHaveBeenCalled();

    buildSpy.mockRestore();
  });

  it('marks settled and schedules retry when initial start fails', async () => {
    vi.useFakeTimers();
    const fakeConnection = {
      state: HubConnectionState.Disconnected as HubConnectionState,
      on: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn(),
      onclose: vi.fn(),
      start: vi.fn().mockRejectedValueOnce(new Error('network')).mockResolvedValueOnce(undefined),
      stop: vi.fn(async () => undefined),
    };
    const { HubConnectionBuilder } = await import('@microsoft/signalr');
    const buildSpy = vi.spyOn(HubConnectionBuilder.prototype, 'build').mockReturnValue(fakeConnection as never);

    TestBed.configureTestingModule({});
    const events = TestBed.inject(Events);
    await events.start();
    expect(events.connected()).toBe(false);
    expect(events.settled()).toBe(true);

    await vi.advanceTimersByTimeAsync(5000);
    expect(fakeConnection.start).toHaveBeenCalledTimes(2);
    expect(events.connected()).toBe(true);

    await events.stop();
    buildSpy.mockRestore();
    vi.useRealTimers();
  });
});
