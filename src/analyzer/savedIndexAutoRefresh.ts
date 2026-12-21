import { execFile } from 'node:child_process';
import * as path from 'node:path';
import type { SavedQueryProvider } from './queryProvider';
import type { SavedUpdateResult } from './savedUpdateClient';

export interface SavedIndexStatus extends SavedUpdateResult {
  freshness: 'fresh' | 'stale';
}

export async function readSavedIndexStatus(options: {
  dotnetPath: string;
  cliPath: string;
  root: string;
  signal: AbortSignal;
}): Promise<SavedIndexStatus> {
  if (
    ![options.dotnetPath, options.cliPath, options.root].every(
      (value) => path.isAbsolute(value) && !value.includes('\0')
    ) ||
    path.extname(options.cliPath).toLowerCase() !== '.dll'
  )
    throw new Error('SAVED_WATCH_CLI_REQUIRED');
  const text = await new Promise<string>((resolve, reject) => {
    execFile(
      options.dotnetPath,
      [options.cliPath, 'sync', '--check', '--json', '--root', options.root],
      {
        cwd: options.root,
        windowsHide: true,
        timeout: 5000,
        maxBuffer: 65536,
        encoding: 'utf8',
        signal: options.signal
      },
      (error, stdout) => (error ? reject(new Error('SAVED_WATCH_UNAVAILABLE')) : resolve(stdout))
    );
  });
  const reply = JSON.parse(text) as Record<string, unknown>;
  if (
    !reply ||
    typeof reply.workspaceId !== 'string' ||
    !reply.workspaceId ||
    typeof reply.snapshotId !== 'string' ||
    !reply.snapshotId ||
    typeof reply.epoch !== 'number' ||
    !Number.isSafeInteger(reply.epoch) ||
    reply.epoch < 1 ||
    (reply.freshness !== 'fresh' && reply.freshness !== 'stale')
  )
    throw new Error('SAVED_WATCH_UNAVAILABLE');
  return {
    workspaceId: reply.workspaceId,
    snapshotId: reply.snapshotId,
    generation: reply.epoch,
    freshness: reply.freshness
  };
}

function sameTuple(left: SavedUpdateResult, right: SavedUpdateResult): boolean {
  return (
    left.workspaceId === right.workspaceId &&
    left.snapshotId === right.snapshotId &&
    left.generation === right.generation
  );
}

export class SavedIndexAutoRefresh {
  private readonly stopped = new AbortController();
  private timer?: ReturnType<typeof setTimeout>;

  constructor(
    private readonly options: {
      provider: () => SavedQueryProvider | undefined;
      captureCurrent: () => () => boolean;
      readStatus: (signal: AbortSignal) => Promise<SavedIndexStatus>;
      load: (signal: AbortSignal) => Promise<SavedQueryProvider>;
      adopt: (next: SavedQueryProvider) => void;
      unavailable: (previous: SavedQueryProvider) => void;
    }
  ) {
    void this.sample();
  }

  private async sample(): Promise<void> {
    const previous = this.options.provider();
    const unchanged = this.options.captureCurrent();
    const current = () =>
      !this.stopped.signal.aborted && this.options.provider() === previous && unchanged();
    let next: SavedQueryProvider | undefined;
    try {
      if (!previous || !current()) return;
      const before = await this.options.readStatus(this.stopped.signal);
      if (!current()) return;
      if (before.freshness !== 'fresh') {
        this.options.unavailable(previous);
        return;
      }
      const old = previous.analysisState('saved').queryMetadata!;
      if (before.workspaceId !== old.workspaceId) throw new Error('SAVED_WATCH_WORKSPACE_CHANGED');
      if (before.generation <= old.generation) {
        if (before.generation < old.generation || before.snapshotId !== old.snapshotId)
          throw new Error('SAVED_WATCH_GENERATION_CHANGED');
        return;
      }
      next = await this.options.load(this.stopped.signal);
      if (!current()) return;
      const after = await this.options.readStatus(this.stopped.signal);
      if (!current()) return;
      const metadata = next.analysisState('saved').queryMetadata!;
      if (
        after.freshness !== 'fresh' ||
        !sameTuple(before, after) ||
        !sameTuple(before, metadata)
      ) {
        this.options.unavailable(previous);
        return;
      }
      this.options.adopt(next);
      next = undefined;
    } catch {
      if (previous && current()) this.options.unavailable(previous);
    } finally {
      next?.dispose();
      if (!this.stopped.signal.aborted) this.timer = setTimeout(() => void this.sample(), 2000);
    }
  }

  dispose(): void {
    this.stopped.abort();
    clearTimeout(this.timer);
  }
}
