import { execFile } from 'node:child_process';
import * as path from 'node:path';
import { promisify } from 'node:util';
import * as vscode from 'vscode';
import { QueryClient, QueryClientError } from '../analyzer/queryClient';
import { ensureSavedQueryDotnet, DotnetNotAvailableError } from '../runtime/ensureDotnet';
import { isInsideRoot, sanitizeSingleLine } from '../security/paths';
import { SavedSourceError } from '../security/savedSource';
import { openSavedLocation } from './openSavedLocation';

type Evidence = {
  kind: string;
  symbol: string;
  change?: string;
  target?: string;
  resolutionKind: string;
  reason?: string;
  signature?: string;
  before?: string;
  after?: string;
  generatorType?: string;
  snapshotId?: string;
  evidenceSpan: { repo: string; filePath: string; startLine: number; endLine: number; tfm: string };
};
type Choice = {
  canonicalKey: string;
  name: string;
  filePath: string;
  startLine: number;
  tfm: string;
  signature: string;
};
type Analysis = {
  generations: {
    repo: string;
    repoId: string;
    generationId: number;
    snapshotId: string;
    freshness: string;
  }[];
  items?: Evidence[];
  changes?: Evidence[];
  relatedDocuments?: (Omit<Evidence, 'kind'> & { heading: string })[];
  frameworks?: { project: string; state: string }[];
  completeness: {
    freshness: string;
    partialReasons: string[];
    excludedProjects: string[];
    unresolved: string[];
    truncatedCounts: Record<string, number>;
    nextOffset?: number;
  };
};
type Row = vscode.QuickPickItem & { span?: Evidence['evidenceSpan']; offset?: number };
type Launch = ConstructorParameters<typeof QueryClient>[0];
type Options = {
  compare: boolean;
  root: string;
  cwd: string;
  cliPath: string;
  current: (opened?: vscode.TextEditor) => boolean;
  stop: AbortController;
};

function label(value: string): string {
  return sanitizeSingleLine(value).replaceAll('$(', '\\$(');
}

function rows(report: Analysis, args: string[], root: string, offset: number) {
  const coverage = report.completeness;
  const stamp = report.generations.find((g) => g.repo === 'local' && g.freshness === 'fresh');
  const comparing = args[0] === 'diff';
  const results = comparing ? report.changes : report.items;
  if (!Array.isArray(results) || !['fresh', 'stale', 'saved'].includes(coverage.freshness))
    throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  const notices: Row[] = [
    ...coverage.partialReasons.map((reason) => ({ label: label(reason), description: 'Partial' })),
    ...coverage.unresolved.map((reason) => ({ label: label(reason), description: 'Unresolved' })),
    ...coverage.excludedProjects.map((name) => ({ label: label(name), description: 'Excluded' })),
    ...Object.entries(coverage.truncatedCounts).map(([key, count]) => ({
      label: count + ' ' + label(key) + ' omitted',
      description: 'Truncated'
    })),
    ...(report.frameworks ?? [])
      .filter((row) => row.state !== 'compared')
      .map((row) => ({
        label: label(row.project),
        description: row.state === 'notApplicable' ? 'Single framework' : 'Not analyzed'
      }))
  ];
  const reviews: Evidence[] = comparing
    ? (report.relatedDocuments ?? []).map((review) => ({
        ...review,
        kind: 'document',
        target: review.heading
      }))
    : [];
  const picks: Row[] = results.concat(reviews).map((item) => {
    const span = item.evidenceSpan;
    if (
      ![
        'VerifiedStatic',
        'GeneratedMapped',
        'HeuristicCandidate',
        'RuntimeObserved',
        'Unresolved'
      ].includes(item.resolutionKind) ||
      !Number.isSafeInteger(span.startLine) ||
      !Number.isSafeInteger(span.endLine) ||
      span.startLine < 1 ||
      span.endLine < span.startLine
    )
      throw new QueryClientError('QUERY_PROTOCOL_INVALID');
    const generated = span.filePath.startsWith('generated/');
    const live =
      stamp &&
      coverage.freshness === 'fresh' &&
      span.repo === 'local' &&
      isInsideRoot(root, span.filePath) &&
      (generated ? item.resolutionKind === 'GeneratedMapped' : !item.generatorType) &&
      (!item.snapshotId || item.snapshotId === stamp.snapshotId) &&
      !(args[1] === '--from' && item.change === 'removed');
    const at =
      label(span.filePath) +
      ':' +
      span.startLine +
      (span.endLine !== span.startLine ? '–' + span.endLine : '');
    const description = [
      item.change,
      item.kind,
      item.resolutionKind,
      span.tfm,
      !live ? 'View only' : generated ? 'Read-only preview' : undefined
    ];
    const comparison = [item.before, item.after].filter(Boolean).join(' → ');
    return {
      label: label(item.symbol + (item.target ? ' → ' + item.target : '')),
      description: label(description.filter(Boolean).join(' · ')),
      detail: [at, label(comparison || item.signature || item.reason || item.generatorType || '')]
        .filter(Boolean)
        .join(' · '),
      span: live ? span : undefined
    };
  });
  if (!comparing && coverage.nextOffset !== undefined) {
    if (
      !Number.isSafeInteger(coverage.nextOffset) ||
      coverage.nextOffset !== offset + results.length ||
      !results.length
    )
      throw new QueryClientError('QUERY_PROTOCOL_INVALID');
    picks.push({ label: 'Show more results', offset: coverage.nextOffset });
  }
  if (notices.length)
    picks.push({ label: 'Coverage', kind: vscode.QuickPickItemKind.Separator }, ...notices);
  const unsaved = vscode.workspace.textDocuments.some(
    (document) =>
      document.isDirty &&
      document.uri.scheme === 'file' &&
      vscode.workspace.getWorkspaceFolder(document.uri)?.uri.fsPath === root
  );
  const title = [
    'SharpDeps',
    results.length + (comparing ? ' changes' : ' results'),
    reviews.length ? reviews.length + ' document references' : '',
    coverage.freshness,
    unsaved ? 'Unsaved edits excluded' : '',
    coverage.partialReasons.length ? 'Partial' : '',
    notices.length ? notices.length + ' coverage notes' : ''
  ]
    .filter(Boolean)
    .join(' · ');
  return { picks, stamp, title };
}

async function requestArgs({ compare, root, current }: Options): Promise<string[] | undefined> {
  if (!compare) {
    const editor = vscode.window.activeTextEditor;
    let value = '';
    if (
      editor &&
      editor.document.uri.scheme === 'file' &&
      vscode.workspace.getWorkspaceFolder(editor.document.uri)?.uri.fsPath === root
    ) {
      const range = editor.selection.isEmpty
        ? editor.document.getWordRangeAtPosition(editor.selection.active)
        : editor.selection;
      value =
        range && range.isSingleLine
          ? editor.document.getText(range)
          : path.relative(root, editor.document.uri.fsPath).replaceAll('\\', '/');
    }
    const valid = (s: string) =>
      s.trim() && !s.trim().startsWith('--') && !/\p{Cc}/u.test(s) && s.length <= 8192;
    const symbol = await vscode.window.showInputBox({
      title: 'SharpDeps · Show Change Evidence',
      prompt: 'C# symbol, documentation ID or workspace-relative file',
      value,
      validateInput: (s) => (valid(s) ? undefined : 'Enter one symbol or file.')
    });
    return symbol && valid(symbol) ? ['context-pack', symbol.trim()] : undefined;
  }
  const kind = await vscode.window.showQuickPick(['Target frameworks', 'Saved snapshots'], {
    title: 'SharpDeps · Compare'
  });
  if (!kind || !current()) return;
  if (kind === 'Target frameworks') {
    const valid = (pair: string) => {
      const names = pair.split('..');
      return (
        names.length === 2 &&
        names[0] !== names[1] &&
        names.every((name) => /^[a-z0-9][\w.-]{0,127}$/i.test(name))
      );
    };
    const pair = await vscode.window.showInputBox({
      prompt: 'Target frameworks',
      value: 'net10.0..net11.0',
      validateInput: (s) => (valid(s) ? undefined : 'Enter a pair such as net10.0..net11.0.')
    });
    return pair && valid(pair) ? ['diff', '--tfm', pair] : undefined;
  }
  const valid = (s: string) => /^[a-z0-9][\w.-]{0,63}$/i.test(s);
  const from = await vscode.window.showInputBox({
    prompt: 'Earlier snapshot label',
    validateInput: (s) => (valid(s) ? undefined : 'Enter a snapshot label.')
  });
  if (!from || !valid(from) || !current()) return;
  const to = await vscode.window.showInputBox({
    prompt: 'Later snapshot label (blank for current index)',
    validateInput: (s) => (!s || valid(s) ? undefined : 'Enter a snapshot label.')
  });
  if (to === undefined || (to && !valid(to))) return;
  return ['diff', '--from', from, ...(to ? ['--to', to] : [])];
}

function readReport(launch: Launch, args: string[], { stop, current }: Options) {
  return vscode.window.withProgress(
    {
      location: vscode.ProgressLocation.Notification,
      title: 'SharpDeps · Reading saved evidence',
      cancellable: true
    },
    async (_, cancel) => {
      const listener = cancel.onCancellationRequested(() => stop.abort());
      try {
        if (cancel.isCancellationRequested || !current()) return;
        const { stdout } = await promisify(execFile)(
          launch.dotnetPath,
          [launch.cliPath, ...args, '--json', '--trusted', '--root', launch.root],
          {
            cwd: launch.cwd,
            windowsHide: true,
            encoding: 'utf8',
            timeout: launch.timeoutSeconds * 1000,
            signal: stop.signal,
            maxBuffer: 4 * 1024 * 1024
          }
        );
        return JSON.parse(stdout) as Analysis;
      } catch (failure) {
        const error = failure as { code?: number; stdout?: string };
        const issue = error.stdout ? JSON.parse(error.stdout)?.errors?.[0] : undefined;
        if (
          args[0] === 'context-pack' &&
          error.code === 2 &&
          issue?.code === 'SYMBOL_AMBIGUOUS' &&
          Array.isArray(issue.choices)
        )
          return issue.choices as Choice[];
        throw new QueryClientError(
          typeof issue?.code === 'string' && /^[A-Z_0-9]{1,100}$/.test(issue.code)
            ? issue.code
            : 'QUERY_FAILED'
        );
      } finally {
        listener.dispose();
      }
    }
  );
}

export async function showEvidence(options: Options) {
  const { current, root, stop, cwd, cliPath } = options;
  try {
    if (!vscode.workspace.isTrusted || !current()) return;
    let args = await requestArgs(options);
    if (!args || !current()) return;
    const { dotnetPath } = await ensureSavedQueryDotnet();
    if (!current()) return;
    const timeoutSeconds = vscode.workspace
      .getConfiguration('sharpdeps')
      .get<number>('analysisTimeoutSeconds', 180);
    if (
      !path.isAbsolute(cliPath) ||
      path.extname(cliPath).toLowerCase() !== '.dll' ||
      !Number.isInteger(timeoutSeconds) ||
      timeoutSeconds < 1 ||
      timeoutSeconds > 3600
    )
      throw new QueryClientError('QUERY_ARGUMENT_INVALID');
    const launch = { root, cliPath, cwd, dotnetPath, timeoutSeconds };
    let report = await readReport(launch, args, options);
    if (!report || !current()) return;
    if (Array.isArray(report)) {
      const choice = await vscode.window.showQuickPick(
        report.slice(0, 32).map((c) => ({
          label: label(c.name),
          description: label(c.tfm + ' · ' + c.filePath + ':' + c.startLine),
          detail: label(c.signature),
          key: c.canonicalKey
        })),
        { title: 'SharpDeps · Choose a declaration', matchOnDetail: true, matchOnDescription: true }
      );
      if (
        !choice ||
        !current() ||
        typeof choice.key !== 'string' ||
        !/^[a-f0-9]{64}$/.test(choice.key)
      )
        return;
      args = ['context-pack', choice.key];
      report = await readReport(launch, args, options);
      if (!report || !current() || Array.isArray(report)) return;
    }
    const generations = JSON.stringify(report.generations);
    let offset = 0;
    let selected: Row;
    let stamp: Analysis['generations'][number] | undefined;
    for (;;) {
      const page = rows(report, args, root, offset);
      if (!page.picks.length) {
        void vscode.window.showInformationMessage(page.title);
        return;
      }
      const picked = await vscode.window.showQuickPick(page.picks, {
        title: page.title,
        matchOnDescription: true,
        matchOnDetail: true,
        placeHolder: 'Filter by symbol, evidence, path or target framework'
      });
      if (!picked || !current()) return;
      if (picked.offset === undefined) {
        selected = picked;
        stamp = page.stamp;
        break;
      }
      offset = picked.offset;
      report = await readReport(launch, [...args, '--offset', String(offset)], options);
      if (!current()) return;
      if (!report || Array.isArray(report) || JSON.stringify(report.generations) !== generations)
        throw new SavedSourceError('QUERY_ANALYSIS_EXPIRED');
    }
    if (!selected.span || !stamp) return;
    const relativePath = selected.span.filePath;
    const generated = relativePath.startsWith('generated/');
    const client = new QueryClient({ ...launch, trusted: generated });
    const close = () => void client.dispose();
    stop.signal.addEventListener('abort', close, { once: true });
    try {
      const { contentHash, snapshot, generatedSource, truncationReasons } = await client.request({
        requestId: 'evidence',
        kind: generated ? 'GeneratedSource' : 'File',
        path: relativePath,
        scope: { variantIds: [] }
      });
      if (!current()) return;
      if (
        snapshot.workspaceId !== stamp.repoId ||
        snapshot.id !== stamp.snapshotId ||
        snapshot.generation !== stamp.generationId
      )
        throw new SavedSourceError('QUERY_ANALYSIS_EXPIRED');
      if (truncationReasons.includes('GENERATED_SOURCE_TOO_LARGE'))
        throw new SavedSourceError('QUERY_SOURCE_LIMIT');
      if (!contentHash || generated !== (generatedSource !== undefined))
        throw new SavedSourceError('QUERY_SOURCE_UNAVAILABLE');
      await openSavedLocation(
        { root, relativePath, contentHash, generatedSource, span: { start: 0, end: 0, length: 0 } },
        current,
        selected.span
      );
    } finally {
      stop.signal.removeEventListener('abort', close);
      await client.dispose();
    }
  } catch (error) {
    if (!current()) return;
    const message =
      error instanceof SavedSourceError ||
      error instanceof DotnetNotAvailableError ||
      error instanceof QueryClientError
        ? error.message
        : 'The saved evidence is unavailable.';
    void vscode.window.showWarningMessage('SharpDeps: ' + message);
  }
}
