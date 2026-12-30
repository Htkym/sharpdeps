import * as path from 'node:path';
import type { HostToWebviewMessage, SavedUpdatePhase, Scope } from './view/protocolV2';
import * as vscode from 'vscode';
import { ensureSavedQueryDotnet, DotnetNotAvailableError } from './runtime/ensureDotnet';
import { QueryClient, QueryClientError } from './analyzer/queryClient';
import { SavedQueryProvider } from './analyzer/queryProvider';
import { affectsSavedInput } from './analyzer/savedInputChanges';
import { SavedIndexAutoRefresh, readSavedIndexStatus } from './analyzer/savedIndexAutoRefresh';
import { CodeMapPanel } from './view/codeMapPanel';
import { openSavedLocation, registerGeneratedSources } from './commands/openSavedLocation';
import { showEvidence } from './commands/showEvidence';
import { updateSavedIndex } from './commands/updateSavedIndex';
import { SavedUpdateError, type SavedUpdateResult } from './analyzer/savedUpdateClient';
import { readRevealUri, trustDecision } from './security/trust';

export function activate(context: vscode.ExtensionContext) {
  const output = vscode.window.createOutputChannel('SharpDeps');
  const bundledCli = path.join(
    context.extensionUri.fsPath,
    'analyzer',
    'bin',
    'cli',
    'SharpDeps.Cli.dll'
  );
  const cliPath = () =>
    vscode.workspace.isTrusted
      ? vscode.workspace
          .getConfiguration('sharpdeps')
          .get<string>('savedIndexCliPath', '')
          .trim() || bundledCli
      : bundledCli;
  const inWorkspace = (root: string) =>
    vscode.workspace.workspaceFolders?.some(
      (folder) => folder.uri.scheme === 'file' && folder.uri.fsPath === root
    ) ?? false;
  const projectionLimits = () => {
    const config = vscode.workspace.getConfiguration('sharpdeps');
    return {
      maxNodes: config.get<number>('maxVisibleTypes', 100),
      maxProjects: config.get<number>('maxProjects', 60),
      maxEdges: config.get<number>('maxEdges', 200)
    };
  };
  let savedProvider: SavedQueryProvider | undefined;
  let savedUpdateStop: AbortController | undefined;
  let savedUpdateAnalysisId: string | undefined;
  let savedUpdatePhase: SavedUpdatePhase = 'idle';
  const savedWatchers: vscode.Disposable[] = [];
  let savedAutoRefresh: SavedIndexAutoRefresh | undefined;
  let savedQueryOptions: ConstructorParameters<typeof QueryClient>[0] | undefined;
  let pendingSavedClient: QueryClient | undefined;
  const bridge = {
    async handle(message: unknown): Promise<HostToWebviewMessage> {
      return (
        savedProvider?.handle(message) ?? {
          type: 'error',
          code: 'INDEX_MISSING',
          message: 'Open a saved SharpDeps index.'
        }
      );
    }
  };
  let requestGeneration = 0;
  let inputVersion = 0;
  let evidenceStop: AbortController | undefined;
  const VIEW_STATE_KEY = 'sharpdeps.viewState';
  context.subscriptions.push(output, {
    dispose: () => {
      evidenceStop?.abort();
      requestGeneration++;
      closePendingSavedClient();
      closeSavedProvider();
    }
  });

  async function chooseRoot(requested?: vscode.Uri): Promise<string | undefined> {
    if (requested)
      return requested.scheme === 'file'
        ? vscode.workspace.getWorkspaceFolder(requested)?.uri.fsPath
        : undefined;
    if (savedProvider) return savedProvider.root;
    const selected = vscode.window.activeTextEditor?.document.uri;
    if (selected?.scheme === 'file') {
      const active = vscode.workspace.getWorkspaceFolder(selected);
      if (active) return active.uri.fsPath;
    }
    const folders = (vscode.workspace.workspaceFolders ?? []).filter(
      (f) => f.uri.scheme === 'file'
    );
    if (folders.length === 1) return folders[0].uri.fsPath;
    if (!folders.length) {
      void vscode.window.showInformationMessage('SharpDeps: Open a local workspace folder.');
      return;
    }
    const choice = await vscode.window.showQuickPick(
      folders.map((folder) => ({ label: folder.name, folder })),
      { placeHolder: 'Select a SharpDeps workspace' }
    );
    return choice?.folder.uri.fsPath;
  }

  function requireTrustedWorkspace(): boolean {
    const decision = trustDecision(vscode.workspace.isTrusted);
    if (decision.allowed) {
      return true;
    }

    output.appendLine('Analysis refused: the workspace is not trusted.');
    void vscode.window
      .showWarningMessage(decision.message ?? 'SharpDeps: 解析できません。', '信頼を管理')
      .then((choice) => {
        if (choice === '信頼を管理') {
          void vscode.commands.executeCommand('workbench.trust.manage');
        }
      });
    return false;
  }

  function savedUpdateState():
    Extract<HostToWebviewMessage, { type: 'savedUpdateState' }> | undefined {
    if (!savedProvider) return;
    return {
      type: 'savedUpdateState',
      analysisId: savedProvider.analysisId,
      phase: savedUpdateAnalysisId === savedProvider.analysisId ? savedUpdatePhase : 'idle',
      canUpdate: vscode.workspace.isTrusted && !savedUpdateStop
    };
  }

  function notifySavedUpdateState(): void {
    const state = savedUpdateState();
    if (state) CodeMapPanel.currentPanel?.notifySavedUpdateState(state);
  }

  function cancelAnalysis(analysisId?: string): void {
    if (analysisId && savedProvider?.analysisId !== analysisId) return;
    if (savedUpdateStop) {
      savedUpdatePhase = 'cancelling';
      savedUpdateStop.abort();
      notifySavedUpdateState();
    }
    if (!analysisId) {
      requestGeneration++;
      closePendingSavedClient();
    }
  }

  async function updateCurrentSavedIndex(analysisId?: string, target?: vscode.Uri): Promise<void> {
    const provider = savedProvider;
    if (analysisId && provider?.analysisId !== analysisId) return;
    if (!requireTrustedWorkspace() || savedUpdateStop) {
      notifySavedUpdateState();
      return;
    }
    const ticket = ++requestGeneration;
    closePendingSavedClient();
    const version = inputVersion;
    const stop = new AbortController();
    savedUpdateStop = stop;
    savedUpdateAnalysisId = provider?.analysisId;
    savedUpdatePhase = 'selecting';
    notifySavedUpdateState();
    try {
      const root = await chooseRoot(target);
      const current = () =>
        savedProvider === provider &&
        requestGeneration === ticket &&
        savedUpdateStop === stop &&
        !!root &&
        inWorkspace(root) &&
        vscode.workspace.isTrusted;
      if (!root || !current() || stop.signal.aborted) return;
      const result = await updateSavedIndex({
        root,
        cliPath: cliPath(),
        target: target && /\.(?:csproj|slnx?|slnf)$/i.test(target.fsPath) ? target : undefined,
        current,
        stop,
        output,
        onUpdating: () => {
          if (current()) {
            savedUpdatePhase = 'updating';
            notifySavedUpdateState();
          }
        },
        onCancelling: () => {
          if (current()) {
            savedUpdatePhase = 'cancelling';
            notifySavedUpdateState();
          }
        }
      });
      if (result && current() && !stop.signal.aborted)
        await showSavedIndex(vscode.Uri.file(root), {
          expected: result,
          updateInputVersion: version
        });
      savedUpdatePhase = stop.signal.aborted ? 'cancelled' : 'idle';
    } catch (error) {
      savedUpdatePhase = stop.signal.aborted ? 'cancelled' : 'failed';
      if (!stop.signal.aborted && savedProvider === provider) {
        output.appendLine(error instanceof Error ? error.message : 'Index update failed.');
        void vscode.window.showWarningMessage(
          error instanceof SavedUpdateError
            ? 'SharpDeps: ' + error.message
            : 'SharpDeps: The index update could not be confirmed. Refresh the map to check the saved generation.'
        );
      }
    } finally {
      if (savedUpdateStop === stop) {
        savedUpdateStop = undefined;
        if (savedUpdatePhase === 'selecting') savedUpdatePhase = 'idle';
        notifySavedUpdateState();
      }
    }
  }

  function closeSavedProvider(): void {
    savedAutoRefresh?.dispose();
    savedAutoRefresh = undefined;
    savedQueryOptions = undefined;
    savedUpdateStop?.abort();
    savedWatchers.splice(0).forEach((watcher) => watcher.dispose());
    savedProvider?.dispose();
    savedProvider = undefined;
  }

  function publishSavedProvider(candidate: SavedQueryProvider): void {
    const watchers = watchSavedResult(candidate);
    savedWatchers.splice(0).forEach((watcher) => watcher.dispose());
    savedProvider?.dispose();
    savedProvider = candidate;
    savedWatchers.push(...watchers);
    CodeMapPanel.currentPanel?.notifyAnalysis(candidate.analysisId);
  }

  function configureSavedAutoRefresh(): void {
    savedAutoRefresh?.dispose();
    savedAutoRefresh = undefined;
    const launch = savedQueryOptions;
    const config = vscode.workspace.getConfiguration('sharpdeps');
    const enabled = () =>
      vscode.workspace.isTrusted &&
      launch !== undefined &&
      inWorkspace(launch.root) &&
      savedProvider?.root === launch.root &&
      vscode.workspace.getConfiguration('sharpdeps').get<boolean>('savedIndexAutoRefresh', false);
    if (!launch || !savedProvider || !enabled()) return;
    savedAutoRefresh = new SavedIndexAutoRefresh({
      provider: () => savedProvider,
      captureCurrent: () => {
        const ticket = requestGeneration,
          version = inputVersion;
        return () =>
          enabled() && !savedUpdateStop && requestGeneration === ticket && inputVersion === version;
      },
      readStatus: (signal) => readSavedIndexStatus({ ...launch, signal }),
      load: async (signal) => {
        const client = new QueryClient(launch);
        const dispose = () => client.dispose();
        signal.addEventListener('abort', dispose, { once: true });
        try {
          if (signal.aborted) throw new QueryClientError('QUERY_SESSION_CLOSED');
          return await SavedQueryProvider.create(
            client,
            launch.root,
            config.get<string>('savedIndexVariant', '').trim() || undefined,
            projectionLimits()
          );
        } catch (error) {
          client.dispose();
          throw error;
        } finally {
          signal.removeEventListener('abort', dispose);
        }
      },
      adopt: (candidate) => {
        if (
          vscode.workspace.textDocuments.some(
            (document) =>
              document.isDirty &&
              document.uri.scheme === 'file' &&
              affectsSavedInput(candidate.root, document.uri.fsPath)
          )
        )
          candidate.markStale('unsavedChange');
        publishSavedProvider(candidate);
        output.appendLine(
          `Saved watch generation displayed: ${candidate.analysisState('saved').queryMetadata!.generation}. Freshness remains unverified.`
        );
      },
      unavailable: (previous) => {
        previous.markStale('unknown');
        CodeMapPanel.currentPanel?.notifyStale(previous.analysisId, 'unknown');
      }
    });
  }

  function closePendingSavedClient(): void {
    pendingSavedClient?.dispose();
    pendingSavedClient = undefined;
  }

  function panelHost(): Parameters<typeof CodeMapPanel.show>[1] {
    return {
      bridge,
      output,
      currentAnalysisId: () => savedProvider?.analysisId,
      savedUpdateState,
      onUpdateSavedIndex: (analysisId) => void updateCurrentSavedIndex(analysisId),
      savedAnalysisState: (analysisId) =>
        savedProvider?.analysisId === analysisId
          ? savedProvider.analysisState(path.basename(savedProvider.root))
          : undefined,
      savedStaleReason: (analysisId) =>
        savedProvider?.analysisId === analysisId ? savedProvider.staleReason : undefined,
      prepareSavedExport: (request) => {
        const provider = savedProvider;
        if (!provider) throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
        const prepared = provider.prepareSavedExportFor(request);
        const assertCurrent = (): void => {
          if (
            savedProvider !== provider ||
            !(vscode.workspace.workspaceFolders ?? []).some(
              (folder) => folder.uri.scheme === 'file' && folder.uri.fsPath === provider.root
            )
          )
            throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
          prepared.assertCurrent();
        };
        assertCurrent();
        return { ...prepared, assertCurrent };
      },
      openSavedSource: async (request, current = () => true) => {
        const provider = savedProvider;
        if (!provider) throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
        const prepared =
          request.type === 'openCandidateDeclaration'
            ? provider.prepareCandidateSource(request)
            : { location: provider.resolveSource(request), assertCurrent: undefined };
        await openSavedLocation(prepared.location, () => {
          try {
            prepared.assertCurrent?.();
          } catch {
            return false;
          }
          return (
            current() &&
            savedProvider === provider &&
            (vscode.workspace.workspaceFolders ?? []).some(
              (folder) => folder.uri.scheme === 'file' && folder.uri.fsPath === provider.root
            )
          );
        });
      },
      dismissCandidateInvestigation: (request) => {
        if (!savedProvider || request.analysisId !== savedProvider.analysisId)
          throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
        savedProvider.dismissCandidateInvestigation(request.originId);
      },
      targetName: () => (savedProvider ? path.basename(savedProvider.root) : 'sharpdeps'),
      saveViewState: (state) => void context.workspaceState.update(VIEW_STATE_KEY, state),
      loadViewState: () => context.workspaceState.get<Record<string, unknown>>(VIEW_STATE_KEY),
      onAnalyze: () => void showSavedIndex(),
      onCancel: cancelAnalysis,
      onDispose: () => {
        cancelAnalysis();
        closeSavedProvider();
      }
    };
  }
  context.subscriptions.push(
    registerGeneratedSources(),
    vscode.workspace.onDidGrantWorkspaceTrust(notifySavedUpdateState),
    vscode.window.registerWebviewPanelSerializer(CodeMapPanel.viewType, {
      async deserializeWebviewPanel(panel, state) {
        if (state && typeof state === 'object')
          await context.workspaceState.update(VIEW_STATE_KEY, state);
        CodeMapPanel.restore(panel, context.extensionUri, panelHost());
        if (!savedProvider && vscode.workspace.workspaceFolders?.length === 1)
          await showSavedIndex();
      }
    })
  );

  const changed = (uri: vscode.Uri, reason: 'savedChange' | 'unsavedChange') => {
    if (uri.scheme !== 'file') return;
    const provider = savedProvider;
    if (provider && !affectsSavedInput(provider.root, uri.fsPath)) return;
    inputVersion++;
    if (provider) {
      provider.markStale(reason);
      CodeMapPanel.currentPanel?.notifyStale(provider.analysisId, reason);
    }
  };

  function watchSavedResult(provider: SavedQueryProvider): vscode.Disposable[] {
    const watchers: vscode.Disposable[] = [];
    const watch = (directory: string, pattern: string) => {
      const watcher = vscode.workspace.createFileSystemWatcher(
        new vscode.RelativePattern(directory, pattern)
      );
      const notify = (uri: vscode.Uri) => {
        if (savedProvider === provider && affectsSavedInput(provider.root, uri.fsPath))
          changed(uri, 'savedChange');
      };
      watchers.push(watcher);
      watchers.push(
        watcher.onDidCreate(notify),
        watcher.onDidChange(notify),
        watcher.onDidDelete(notify)
      );
    };
    try {
      watch(provider.root, '**/*');
      for (let ancestor = path.dirname(provider.root); ; ancestor = path.dirname(ancestor)) {
        watch(
          ancestor,
          process.platform === 'win32'
            ? '*'
            : '{global.json,Directory.Build.props,Directory.Build.targets,Directory.Packages.props,NuGet.Config,nuget.config}'
        );
        if (path.dirname(ancestor) === ancestor) break;
      }
      return watchers;
    } catch (error) {
      watchers.forEach((watcher) => watcher.dispose());
      throw error;
    }
  }
  context.subscriptions.push(
    vscode.workspace.onDidChangeTextDocument((event) => {
      if (event.document.isDirty) changed(event.document.uri, 'unsavedChange');
    }),
    vscode.workspace.onDidSaveTextDocument((document) => changed(document.uri, 'savedChange')),
    vscode.workspace.onDidChangeConfiguration((event) => {
      if (!event.affectsConfiguration('sharpdeps')) return;
      evidenceStop?.abort();
      inputVersion++;
      if (savedProvider) {
        savedProvider.markStale('profileChange');
        CodeMapPanel.currentPanel?.notifyStale(savedProvider.analysisId, 'profileChange');
      }
      if (
        event.affectsConfiguration('sharpdeps.savedIndexVariant') ||
        event.affectsConfiguration('sharpdeps.savedIndexCliPath') ||
        event.affectsConfiguration('sharpdeps.dotnetPath')
      ) {
        cancelAnalysis();
        savedAutoRefresh?.dispose();
        savedAutoRefresh = undefined;
        savedQueryOptions = undefined;
      } else configureSavedAutoRefresh();
    })
  );

  async function inspectEvidence(compare: boolean) {
    if (!requireTrustedWorkspace()) return;
    evidenceStop?.abort();
    const stop = new AbortController();
    evidenceStop = stop;
    const editor = vscode.window.activeTextEditor;
    const position = editor?.selection;
    const version = editor?.document.version;
    const inputs = inputVersion;
    const uri = editor?.document.uri;
    try {
      const root = await chooseRoot(
        uri?.scheme === 'file' && vscode.workspace.getWorkspaceFolder(uri) ? uri : undefined
      );
      const current = (opened?: vscode.TextEditor) =>
        !stop.signal.aborted &&
        vscode.workspace.isTrusted &&
        !!root &&
        inWorkspace(root) &&
        inputVersion === inputs &&
        vscode.window.activeTextEditor === (opened ?? editor) &&
        (!!opened ||
          !editor ||
          (position !== undefined &&
            editor.document.version === version &&
            editor.selection.isEqual(position)));
      if (!root || !current()) return;
      await showEvidence({
        compare,
        root,
        cwd: context.extensionUri.fsPath,
        cliPath: cliPath(),
        current,
        stop
      });
    } finally {
      if (evidenceStop === stop) evidenceStop = undefined;
    }
  }

  async function showTypeFromEditor(kind: 'dependencies' | 'dependents'): Promise<void> {
    if (!requireTrustedWorkspace()) return;
    const editor = vscode.window.activeTextEditor;
    if (!editor || editor.document.uri.scheme !== 'file') {
      void vscode.window.showInformationMessage('SharpDeps: Select an indexed source file.');
      return;
    }
    const version = editor.document.version;
    const dirty = editor.document.isDirty;
    const inputs = inputVersion;
    const position = editor.selection.active;
    const current = () =>
      vscode.workspace.isTrusted &&
      vscode.window.activeTextEditor === editor &&
      editor.document.version === version &&
      editor.document.isDirty === dirty &&
      inputVersion === inputs &&
      editor.selection.active.isEqual(position);
    const folder = vscode.workspace.getWorkspaceFolder(editor.document.uri);
    if (!folder) return;
    const relative = path
      .relative(folder.uri.fsPath, editor.document.uri.fsPath)
      .replaceAll('\\', '/');
    const offset = editor.document.offsetAt(position);
    const text = editor.document.getText();
    const resolve = async (provider: SavedQueryProvider) => {
      if (!current()) return;
      try {
        const id = await provider.typeAt(relative, offset, text, dirty);
        if (!current()) return;
        if (id) return { kind, id, depth: 1, dirtyRemapped: dirty } as const;
        void vscode.window.showInformationMessage(
          'SharpDeps: No indexed type declaration at the cursor.'
        );
      } catch (error) {
        if (current())
          void vscode.window.showWarningMessage(
            error instanceof QueryClientError && error.code === 'QUERY_INPUT_LIMIT'
              ? 'SharpDeps: The unsaved file exceeds the 64 KiB query limit. Save it and update the index.'
              : error instanceof Error
                ? error.message
                : 'SharpDeps: The cursor location is unavailable.'
          );
      }
    };
    const provider = savedProvider;
    if (provider?.root !== folder.uri.fsPath || !savedQueryOptions?.trusted) {
      await showSavedIndex(folder.uri, { resolve });
      return;
    }
    const ticket = ++requestGeneration;
    closePendingSavedClient();
    const scope = await resolve(provider);
    if (
      scope &&
      current() &&
      savedProvider === provider &&
      requestGeneration === ticket &&
      inWorkspace(provider.root)
    )
      CodeMapPanel.show(context.extensionUri, panelHost()).revealEntity(scope.id, scope, 'type');
  }

  async function showSavedIndex(
    requestedTarget?: vscode.Uri,
    {
      expected,
      updateInputVersion,
      resolve
    }: {
      expected?: SavedUpdateResult;
      updateInputVersion?: number;
      resolve?: (provider: SavedQueryProvider) => Promise<(Scope & { id: string }) | undefined>;
    } = {}
  ): Promise<void> {
    const savedStartVersion = inputVersion;
    const ticket = ++requestGeneration;
    closePendingSavedClient();
    const root = await chooseRoot(requestedTarget);
    if (!root || ticket !== requestGeneration || !inWorkspace(root)) return;
    let candidate: SavedQueryProvider | undefined;
    try {
      const dotnet = await ensureSavedQueryDotnet();
      if (ticket !== requestGeneration || !inWorkspace(root)) return;
      const config = vscode.workspace.getConfiguration('sharpdeps');
      const launch = {
        dotnetPath: dotnet.dotnetPath,
        cliPath: cliPath(),
        trusted: vscode.workspace.isTrusted,
        root,
        cwd: context.extensionUri.fsPath,
        timeoutSeconds: config.get<number>('analysisTimeoutSeconds', 180)
      };
      const client = new QueryClient(launch);
      pendingSavedClient = client;
      try {
        candidate = await SavedQueryProvider.create(
          client,
          root,
          config.get<string>('savedIndexVariant', '').trim() || undefined,
          projectionLimits()
        );
      } finally {
        if (pendingSavedClient === client) pendingSavedClient = undefined;
      }
      if (ticket !== requestGeneration || !inWorkspace(root)) {
        candidate.dispose();
        return;
      }
      if (expected) {
        const metadata = candidate.analysisState('saved').queryMetadata!;
        if (
          !vscode.workspace.isTrusted ||
          metadata.workspaceId !== expected.workspaceId ||
          metadata.snapshotId !== expected.snapshotId ||
          metadata.generation !== expected.generation
        )
          throw new SavedUpdateError('SAVED_UPDATE_READBACK_CHANGED');
      }
      const scope = await resolve?.(candidate);
      if (
        ticket !== requestGeneration ||
        !inWorkspace(root) ||
        launch.trusted !== vscode.workspace.isTrusted ||
        (resolve && (!scope || inputVersion !== savedStartVersion || !vscode.workspace.isTrusted))
      ) {
        candidate.dispose();
        return;
      }
      candidate.inheritStaleness(savedProvider);
      const candidateRoot = candidate.root;
      if (
        inputVersion !== savedStartVersion ||
        (updateInputVersion !== undefined && inputVersion !== updateInputVersion) ||
        vscode.workspace.textDocuments.some(
          (document) =>
            document.isDirty &&
            document.uri.scheme === 'file' &&
            affectsSavedInput(candidateRoot, document.uri.fsPath)
        )
      )
        candidate.markStale('unknown');
      savedAutoRefresh?.dispose();
      savedAutoRefresh = undefined;
      const panel = CodeMapPanel.show(context.extensionUri, panelHost());
      publishSavedProvider(candidate);
      if (scope) panel.revealEntity(scope.id, scope, 'type');
      savedQueryOptions = launch;
      configureSavedAutoRefresh();
      output.appendLine(
        `Read-only saved index: ${candidate.analysisId}. Refresh reads the saved generation.`
      );
    } catch (error) {
      if (candidate && savedProvider === candidate) closeSavedProvider();
      else candidate?.dispose();
      if (ticket !== requestGeneration) return;
      if (expected) throw error;
      output.appendLine(error instanceof Error ? error.message : 'Saved index unavailable.');
      const moved = error instanceof QueryClientError && error.code === 'WORKTREE_BASE_CHANGED';
      if (moved && savedProvider?.root === root) {
        savedProvider.markStale('unknown');
        CodeMapPanel.currentPanel?.notifyStale(savedProvider.analysisId, 'unknown');
      }
      if (
        error instanceof QueryClientError &&
        (moved || error.code === 'INDEX_MISSING' || error.code === 'INDEX_NO_SNAPSHOT') &&
        vscode.workspace.isTrusted
      ) {
        const create = await vscode.window.showInformationMessage(
          moved
            ? 'SharpDeps: The main index changed. Update this worktree to load its changes.'
            : 'SharpDeps: This workspace has no index. Creating one evaluates the selected project and can run project code.',
          moved ? 'Update Saved Index' : 'Create Index'
        );
        if (create && requestGeneration === ticket && inWorkspace(root))
          await updateCurrentSavedIndex(undefined, requestedTarget ?? vscode.Uri.file(root));
      } else {
        void vscode.window.showWarningMessage(
          error instanceof DotnetNotAvailableError
            ? error.message
            : 'SharpDeps: Could not open the saved index. Check the runtime and selected variant, then run Update Saved Index.'
        );
      }
    }
  }

  context.subscriptions.push(
    vscode.window.registerUriHandler({
      async handleUri(uri) {
        const selection = readRevealUri(
          uri,
          vscode.workspace.isTrusted,
          vscode.env.uriScheme,
          context.extension.id
        );
        if (!selection) return;
        const { sid, to } = selection;
        await showSavedIndex(undefined, {
          resolve: async (provider) => ({
            ...(await provider.reveal(sid, to)),
            kind: to ? 'shortestPath' : 'impact',
            depth: 8
          })
        });
      }
    }),
    vscode.workspace.onDidChangeWorkspaceFolders(() => {
      evidenceStop?.abort();
      cancelAnalysis();
      const provider = savedProvider;
      if (
        provider &&
        !(vscode.workspace.workspaceFolders ?? []).some(
          (folder) => folder.uri.scheme === 'file' && folder.uri.fsPath === provider.root
        )
      ) {
        requestGeneration++;
        CodeMapPanel.currentPanel?.notifyFailure(
          provider.analysisId,
          'The saved workspace folder was removed.',
          true
        );
        closePendingSavedClient();
        closeSavedProvider();
      }
      configureSavedAutoRefresh();
    }),
    vscode.commands.registerCommand('sharpdeps.updateSavedIndex', () => updateCurrentSavedIndex()),
    vscode.commands.registerCommand('sharpdeps.showEvidence', () => inspectEvidence(false)),
    vscode.commands.registerCommand('sharpdeps.compareSnapshots', () => inspectEvidence(true)),
    vscode.commands.registerCommand('sharpdeps.showDependencyMap', (uri?: vscode.Uri) =>
      showSavedIndex(uri)
    ),
    vscode.commands.registerCommand('sharpdeps.refresh', () => showSavedIndex()),
    vscode.commands.registerCommand('sharpdeps.showTypeDependencies', () =>
      showTypeFromEditor('dependencies')
    ),
    vscode.commands.registerCommand('sharpdeps.showTypeDependents', () =>
      showTypeFromEditor('dependents')
    ),
    vscode.commands.registerCommand(
      'sharpdeps.copyMermaid',
      () => void CodeMapPanel.currentPanel?.copyMermaid()
    ),
    vscode.commands.registerCommand('sharpdeps.exportSvg', () =>
      CodeMapPanel.currentPanel?.requestExport('svg')
    ),
    vscode.commands.registerCommand('sharpdeps.exportPng', () =>
      CodeMapPanel.currentPanel?.requestExport('png')
    )
  );

  return {
    getCurrentAnalysisId: () => savedProvider?.analysisId,
    getCurrentSnapshot: () => savedProvider?.analysisState('saved').queryMetadata,
    getViewState: () => context.workspaceState.get<Record<string, unknown>>(VIEW_STATE_KEY)
  };
}
