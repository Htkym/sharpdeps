import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { createHash } from 'node:crypto';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';
import { registerGeneratedSources } from './openSavedLocation';
import { showEvidence } from './showEvidence';

vi.mock('vscode', () => ({
  Uri: {
    file: (fsPath: string) => ({ fsPath }),
    from: (uri: { scheme: string; path: string }) => ({
      ...uri,
      toString: () => uri.scheme + ':' + uri.path
    })
  },
  ProgressLocation: { Notification: 1 },
  QuickPickItemKind: { Separator: -1 },
  Range: class {
    constructor(
      readonly start: object,
      readonly end: object
    ) {}
  },
  Selection: class {
    constructor(
      readonly start: object,
      readonly end: object
    ) {}
  },
  TextEditorRevealType: { InCenterIfOutsideViewport: 0 },
  workspace: {
    isTrusted: true,
    textDocuments: [],
    openTextDocument: vi.fn(),
    registerTextDocumentContentProvider: vi.fn(),
    getConfiguration: () => ({ get: () => 10 })
  },
  window: {
    showInputBox: vi.fn(),
    showQuickPick: vi.fn(),
    showInformationMessage: vi.fn(),
    showWarningMessage: vi.fn(),
    showTextDocument: vi.fn(),
    withProgress: (_: unknown, run: (_: unknown, token: unknown) => unknown) =>
      run(
        {},
        {
          onCancellationRequested: () => ({ dispose: vi.fn() })
        }
      )
  }
}));
vi.mock('../runtime/ensureDotnet', () => ({
  ensureSavedQueryDotnet: async () => ({ dotnetPath: process.execPath }),
  DotnetNotAvailableError: class extends Error {}
}));

let root: string;
const source = 'class A {\r\n  void Work() {}\r\n}';
const row = {
  kind: 'calls',
  resolutionKind: 'VerifiedStatic',
  symbol: 'A.Work',
  evidenceSpan: { repo: 'local', filePath: 'App.cs', startLine: 2, endLine: 2, tfm: 'net11.0' }
};
const fresh = {
  generations: [
    { repo: 'local', repoId: 'ws', snapshotId: 'index', generationId: 2, freshness: 'fresh' }
  ],
  completeness: {
    freshness: 'fresh',
    partialReasons: [],
    unresolved: [],
    excludedProjects: [],
    truncatedCounts: {}
  }
};
function run(report: unknown, compare = false, current = () => true) {
  fs.writeFileSync(path.join(root, 'report.json'), JSON.stringify(report));
  return showEvidence({
    root,
    cwd: root,
    cliPath: path.join(root, 'fixture.dll'),
    stop: new AbortController(),
    current,
    compare
  });
}
const args = () =>
  fs
    .readFileSync(path.join(root, 'args.txt'), 'utf8')
    .trim()
    .split('\n')
    .map((line) => JSON.parse(line));
const pick = vi.mocked(vscode.window.showQuickPick);
const input = vi.mocked(vscode.window.showInputBox);
const first = () => pick.mockImplementationOnce(async (rows) => (await rows)[0] as never);
beforeEach(() => {
  root = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'sharpdeps-evidence-'));
  fs.writeFileSync(path.join(root, 'App.cs'), '\ufeff' + source);
  fs.writeFileSync(
    path.join(root, 'fixture.dll'),
    String.raw`
    const fs=require('node:fs');
    const args=process.argv.slice(2);
    fs.appendFileSync('args.txt', JSON.stringify(args)+'\n');
    const report=JSON.parse(fs.readFileSync('report.json','utf8'));
    if(args[0]==='relations') {
      require('node:readline').createInterface({input:process.stdin}).on('line',line=>{
        const request=JSON.parse(line);
        const generated = request.kind==='GeneratedSource' && request.path==='generated/A.g.cs' && args.includes('--trusted');
        const snapshot={workspaceId:'ws',id:'index',generation:2,coverage:'CompleteWithinScope',variantIds:[],variantCount:0,freshness:'unverified'};
        console.log(JSON.stringify({apiVersion:'1',requestId:request.requestId,snapshot,items:[],candidates:[],unresolved:[],truncated:false,truncationReasons:[],diagnostics:[],errors:[],
          generatedSource: generated ? report.text : undefined,
          contentHash: generated ? report.hash : request.kind==='File' && request.path==='App.cs'? '${createHash(
            'sha256'
          )
            .update('\ufeff' + source)
            .digest('hex')}' : undefined}));
      });
    } else if(args[1]==='Secret') {
      console.error('private compiler details');
      console.log(JSON.stringify({errors:[{code:'SYMBOL_NOT_FOUND',message:'private compiler details'}]}));
      process.exitCode=2;
    } else if(args[1]==='Work') {
      console.log(JSON.stringify({errors:[{code:'SYMBOL_AMBIGUOUS',choices:[{canonicalKey:'a'.repeat(64),name:'A.Work',tfm:'net11.0',filePath:'App.cs',startLine:2,signature:'A.Work()'}]}]}));
      process.exitCode=2;
    } else console.log(JSON.stringify(args.includes('--offset') ? report.next : report));
  `
  );
});
afterEach(() => {
  vi.resetAllMocks();
  Object.assign(vscode.workspace, { isTrusted: true });
  fs.rmSync(root, { recursive: true, force: true });
});

describe('change evidence commands', () => {
  it('resolves an overload by its canonical key and reveals only the verified line across a BOM and CRLF', async () => {
    input.mockResolvedValue('Work');
    first();
    first();
    const editor = { selection: undefined, revealRange: vi.fn() };
    vi.mocked(vscode.workspace.openTextDocument).mockResolvedValue({
      getText: () => source,
      isDirty: false,
      lineCount: 3,
      lineAt: (line: number) => ({
        range: { start: { line, column: 0 }, end: { line, column: 16 } }
      })
    } as never);
    vi.mocked(vscode.window.showTextDocument).mockResolvedValue(editor as never);
    await run({ ...fresh, items: [row] });
    expect(args().slice(0, 2)).toEqual(
      ['Work', 'a'.repeat(64)].map((q) => [
        'context-pack',
        q,
        '--json',
        '--trusted',
        '--root',
        root
      ])
    );
    expect(editor.selection).toMatchObject({
      start: { line: 1, column: 0 },
      end: { line: 1, column: 16 }
    });
    expect(editor.revealRange).toHaveBeenCalledOnce();
  });

  it('opens a hash-verified generated declaration from the next page without a disk file', async () => {
    const hash = createHash('sha256').update(source).digest('hex');
    const item = {
      ...row,
      resolutionKind: 'GeneratedMapped',
      generatorType: 'Generator',
      evidenceSpan: { ...row.evidenceSpan, filePath: 'generated/A.g.cs' }
    };
    registerGeneratedSources();
    const [scheme, provider] = vi.mocked(vscode.workspace.registerTextDocumentContentProvider).mock
      .calls[0];
    let uri: vscode.Uri | undefined;
    const token = {} as vscode.CancellationToken;
    vi.mocked(vscode.workspace.openTextDocument).mockImplementation(async (value: unknown) => {
      uri = value as vscode.Uri;
      const text = await provider.provideTextDocumentContent(uri, token);
      return {
        getText: () => text,
        lineCount: 3,
        lineAt: (line: number) => ({ range: { start: { line }, end: { line } } })
      } as never;
    });
    const editor = { revealRange: vi.fn() };
    vi.mocked(vscode.window.showTextDocument).mockResolvedValue(editor as never);
    input.mockResolvedValue('A.Work');
    pick.mockImplementationOnce(async (rows) => (await rows)[1] as never);
    first();
    await run({
      ...fresh,
      items: [row],
      completeness: { ...fresh.completeness, nextOffset: 1 },
      next: { ...fresh, items: [item] },
      text: source,
      hash
    });
    expect(args()[1].slice(0, 4)).toEqual(['context-pack', 'A.Work', '--offset', '1']);
    expect(uri).toMatchObject({ scheme, path: '/' + hash + '/generated/A.g.cs' });
    expect(editor.revealRange).toHaveBeenCalledOnce();
    expect(await provider.provideTextDocumentContent(uri!, token)).toBeUndefined();
    first();
    await run({ ...fresh, items: [item], text: source + 'x', hash });
    expect(vscode.window.showWarningMessage).toHaveBeenCalledWith(
      expect.stringContaining('QUERY_PROTOCOL_INVALID')
    );
    expect(vscode.workspace.openTextDocument).toHaveBeenCalledOnce();
  });

  it('stops paging when the generation changes', async () => {
    input.mockResolvedValue('A.Work');
    pick.mockImplementationOnce(async (rows) => (await rows)[1] as never);
    await run({
      ...fresh,
      items: [row],
      completeness: { ...fresh.completeness, nextOffset: 1 },
      next: { ...fresh, generations: [{ ...fresh.generations[0], generationId: 3 }], items: [row] }
    });
    expect(pick).toHaveBeenCalledOnce();
    expect(vscode.window.showWarningMessage).toHaveBeenCalledWith(
      expect.stringContaining('saved view changed')
    );
    expect(vscode.workspace.openTextDocument).not.toHaveBeenCalled();
  });

  it('keeps uncovered inputs visible even for a comparison with no differences', async () => {
    pick.mockResolvedValueOnce('Target frameworks' as never);
    input.mockResolvedValue('net10.0..net11.0');
    await run(
      {
        ...fresh,
        changes: [],
        frameworks: [{ project: 'Legacy.csproj', state: 'notApplicable' }],
        completeness: {
          ...fresh.completeness,
          partialReasons: ['generator'],
          unresolved: ['tfm'],
          excludedProjects: ['Hidden.csproj'],
          truncatedCounts: { changes: 4 }
        }
      },
      true
    );
    expect(args()).toEqual([
      ['diff', '--tfm', 'net10.0..net11.0', '--json', '--trusted', '--root', root]
    ]);
    expect(pick.mock.calls[1][0]).toEqual(
      expect.arrayContaining(
        ['generator', 'tfm', 'Hidden.csproj', '4 changes omitted', 'Legacy.csproj'].map((label) =>
          expect.objectContaining({ label })
        )
      )
    );
  });

  it('lists related document headings but keeps a previous generation read-only', async () => {
    pick.mockResolvedValueOnce('Target frameworks' as never);
    input.mockResolvedValue('net10.0..net11.0');
    first();
    await run(
      {
        ...fresh,
        changes: [],
        relatedDocuments: [
          {
            ...row,
            heading: 'Using the API',
            resolutionKind: 'HeuristicCandidate',
            snapshotId: 'old'
          }
        ]
      },
      true
    );
    const choices = pick.mock.calls[1][0];
    expect(choices).toEqual([
      expect.objectContaining({
        label: 'A.Work → Using the API',
        description: expect.stringContaining('View only')
      })
    ]);
    expect(vscode.workspace.openTextDocument).not.toHaveBeenCalled();
  });

  it('never navigates a historical removal or an unregistered repository, and rechecks ownership after choosing a result', async () => {
    pick.mockResolvedValueOnce('Saved snapshots' as never);
    input.mockResolvedValueOnce('previous').mockResolvedValueOnce('');
    first();
    await run({ ...fresh, changes: [{ ...row, change: 'removed' }] }, true);
    input.mockResolvedValue('A.Work');
    first();
    await run({
      ...fresh,
      items: [{ ...row, evidenceSpan: { ...row.evidenceSpan, repo: 'other' } }]
    });
    first();
    await run({
      ...fresh,
      items: [row],
      completeness: { ...fresh.completeness, freshness: 'stale' }
    });
    let current = true;
    pick.mockImplementationOnce(async (rows) => {
      current = false;
      return (await rows)[0] as never;
    });
    await run({ ...fresh, items: [row] }, false, () => current);
    expect(args().map((x) => x[0])).toEqual([
      'diff',
      'context-pack',
      'context-pack',
      'context-pack'
    ]);
    expect(vscode.workspace.openTextDocument).not.toHaveBeenCalled();
  });

  it('rejects an updated index before opening any editor', async () => {
    input.mockResolvedValue('A.Work');
    first();
    await run({
      ...fresh,
      items: [row],
      generations: [{ ...fresh.generations[0], generationId: 1 }]
    });
    expect(vscode.window.showWarningMessage).toHaveBeenCalledWith(
      expect.stringContaining('saved view changed')
    );
    expect(vscode.workspace.openTextDocument).not.toHaveBeenCalled();
  });

  it('never launches the CLI for a flag or an untrusted workspace', async () => {
    input.mockResolvedValueOnce('--repo');
    await run({});
    Object.assign(vscode.workspace, { isTrusted: false });
    await run({});
    expect(input).toHaveBeenCalledOnce();
    expect(fs.existsSync(path.join(root, 'args.txt'))).toBe(false);
  });

  it('keeps private diagnostics out of error notifications', async () => {
    input.mockResolvedValueOnce('Secret');
    await run({});
    expect(vscode.window.showWarningMessage).toHaveBeenCalledWith(
      expect.stringContaining('SYMBOL_NOT_FOUND')
    );
    expect(vscode.window.showWarningMessage).not.toHaveBeenCalledWith(
      expect.stringContaining('private compiler details')
    );
  });
});
