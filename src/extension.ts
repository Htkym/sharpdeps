import * as fs from 'node:fs';
import * as path from 'node:path';
import * as os from 'node:os';
import { randomBytes } from 'node:crypto';
import type { ProfileRequest, HostToWebviewMessage, SavedUpdatePhase } from './view/protocolV2';
import * as vscode from 'vscode';
import { resolveAnalysisTarget } from './solution/resolveTarget';
import { resolveParentSolution } from './solution/resolveParentSolution';
import {
  ensureDotnet,
  ensureSemanticDotnet,
  ensureSavedQueryDotnet,
  DotnetNotAvailableError
} from './runtime/ensureDotnet';
import { AnalyzerError, locateAnalyzer } from './analyzer/runAnalyzer';
import { AnalysisController, type AnalysisStage } from './analyzer/analysisController';
import { ReportStore, ReportStoreError } from './analyzer/reportStore';
import { createReportBridge } from './analyzer/reportBridge';
import { QueryClient, QueryClientError } from './analyzer/queryClient';
import { SavedQueryProvider } from './analyzer/queryProvider';
import { affectsSavedInput } from './analyzer/savedInputChanges';
import { SavedIndexAutoRefresh, readSavedOwnerStatus } from './analyzer/savedIndexAutoRefresh';
import type { CodeMapReport } from './analyzer/types';
import { CodeMapPanel } from './view/codeMapPanel';
import { CycleDiagnostics } from './diagnostics/cycleDiagnostics';
import { createGeneratedDocumentProvider } from './generatedDocuments/generatedDocumentProvider';
import { GENERATED_DOCUMENT_SCHEME } from './generatedDocuments/documentUri';
import { resolveTypeAtCursor } from './commands/typeNavigation';
import { openSavedLocation } from './commands/openSavedLocation';
import { updateSavedIndex } from './commands/updateSavedIndex';
import { SavedUpdateError, type SavedUpdateResult } from './analyzer/savedUpdateClient';
import { trustDecision } from './security/trust';

const STAGE_LABELS: Record<AnalysisStage, string> = {
  discover: 'Discovering projects…',
  load: 'Loading projects…',
  compile: 'Compiling…',
  extract: 'Collecting evidence…',
  aggregate: 'Aggregating…',
  write: 'Writing results…'
};

export function activate(context: vscode.ExtensionContext): ReturnType<typeof extensionTestApi> {
  const channel = vscode.window.createOutputChannel('SharpDeps');
  // A short ring buffer so the end-to-end suite can report why a run failed.
  // The channel object itself is not patched: VS Code's output channel properties are
  // read-only, so the tail lives in a thin wrapper.
  const outputTail: string[] = [];
  const output = {
    name: 'SharpDeps',
    append: (value: string) => channel.append(value),
    appendLine: (value: string) => {
      outputTail.push(value);
      if (outputTail.length > 60) {
        outputTail.shift();
      }

      channel.appendLine(value);
    },
    replace: (value: string) => channel.replace(value),
    clear: () => channel.clear(),
    show: (...args: unknown[]) => {
      (channel.show as (...parameters: unknown[]) => void)(...args);
    },
    hide: () => channel.hide(),
    dispose: () => channel.dispose()
  } as unknown as vscode.OutputChannel;
  const diagnostics = new CycleDiagnostics(output);
  const store = new ReportStore({}, vscode.env.language?.split('-')[0] === 'ja' ? 'ja' : 'en');
  const projectionLimits = (granularity: 'project' | 'namespace' | 'type') => {
    const config = vscode.workspace.getConfiguration('sharpdeps');
    return {
      maxNodes: config.get<number>(
        granularity === 'type' ? 'maxVisibleTypes' : 'maxProjects',
        granularity === 'type' ? 100 : 60
      ),
      maxEdges: config.get<number>('maxEdges', 200)
    };
  };
  const legacyBridge = createReportBridge(store, { projectionLimits });
  let savedProvider: SavedQueryProvider | undefined;
  let savedUpdateStop: AbortController | undefined;
  let savedUpdateAnalysisId: string | undefined;
  let savedUpdatePhase: SavedUpdatePhase = 'idle';
  const savedWatchers: vscode.Disposable[] = [];
  let savedAutoRefresh: SavedIndexAutoRefresh | undefined;
  let savedQueryOptions: ConstructorParameters<typeof QueryClient>[0] | undefined;
  let pendingSavedClient: QueryClient | undefined;
  const bridge = { handle: (message: unknown) => (savedProvider ?? legacyBridge).handle(message) };
  context.subscriptions.push(output, diagnostics);

  // Generated code is opened read-only from the analysis result: the provider
  // serves the retained content and never writes a file into the workspace.
  context.subscriptions.push(
    vscode.workspace.registerTextDocumentContentProvider(
      GENERATED_DOCUMENT_SCHEME,
      createGeneratedDocumentProvider(store)
    )
  );

  let workRoot = path.join(context.globalStorageUri?.fsPath ?? context.extensionUri.fsPath, 'runs');
  try {
    fs.mkdirSync(workRoot, { recursive: true });
  } catch {
    workRoot = os.tmpdir();
  }

  const targets = new Map<string, { targetPath: string; solutionPath?: string }>();
  let requestGeneration = 0;
  let activeAnalysisId: string | undefined;
  let inputVersion = 0;
  const storedTarget = context.workspaceState.get<string>('sharpdeps.lastTarget');
  let lastTarget: vscode.Uri | undefined = storedTarget ? vscode.Uri.file(storedTarget) : undefined;
  let lastMode: 'quick' | 'semantic' | undefined;
  let lastProfile: ProfileRequest = { configuration: 'Debug' };
  const VIEW_STATE_KEY = 'sharpdeps.viewState';
  const controller = new AnalysisController({
    workRoot,
    onLog: (line, source) => output.appendLine(`[${source}] ${line}`),
    onProgress: (event) => {
      if (event.analysisId === activeAnalysisId) CodeMapPanel.currentPanel?.notifyProgress(event);
    },
    processFactory: (request, workDirectory) => {
      const launcher = request.executable;
      if (!launcher) throw new AnalyzerError('The analyzer has not been resolved yet.');
      return {
        command: launcher.dotnetPath,
        args: [
          launcher.analyzerPath,
          '--solution',
          request.targetPath,
          '--output',
          path.join(workDirectory, 'report.json'),
          '--analysis-id',
          request.analysisId!,
          '--watch-stdin',
          ...(request.mode === 'semantic'
            ? [
                '--configuration',
                request.configuration ?? 'Debug',
                ...(request.platform ? ['--platform', request.platform] : []),
                ...(request.projectVariants?.length
                  ? ['--project-variants', JSON.stringify(request.projectVariants)]
                  : [])
              ]
            : [
                '--max-projects',
                String(request.maxProjects ?? 60),
                '--max-edges',
                String(request.maxEdges ?? 200)
              ])
        ],
        cwd: path.dirname(request.targetPath)
      };
    },
    onCompleted: async (outcome, isCurrent) => {
      if (!outcome.reportPath) throw new AnalyzerError('The analyzer did not write a result.');
      await store.register({
        directory: path.dirname(outcome.reportPath),
        reportFileName: path.basename(outcome.reportPath),
        ...targets.get(outcome.analysisId),
        isCurrent
      });
    }
  });
  context.subscriptions.push({
    dispose: () => {
      requestGeneration++;
      closeSavedProvider();
      pendingSavedClient?.dispose();
      void controller.dispose();
    }
  });
  const rootDirectory = (
    analysisId = savedProvider?.analysisId ?? store.currentAnalysisId
  ): string | undefined => {
    if (savedProvider && savedProvider.analysisId === analysisId) return savedProvider.root;
    return analysisId ? store.getRootDirectory(analysisId) : undefined;
  };

  /**
   * An untrusted workspace must not run the analyzer: it evaluates MSBuild and project
   * logic. Reading a stored result stays allowed because it is data only.
   */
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
    if (analysisId) {
      if (savedProvider?.analysisId === analysisId) {
        if (savedUpdateStop && savedUpdateAnalysisId === analysisId) {
          savedUpdatePhase = 'cancelling';
          savedUpdateStop.abort();
          notifySavedUpdateState();
        }
        // Keep the pinned reader while this caller waits for cooperative drain.
        return;
      }
      if (activeAnalysisId !== analysisId) return;
    }
    requestGeneration++;
    controller.cancel('user');
    closePendingSavedClient();
    if (savedProvider) {
      CodeMapPanel.currentPanel?.notifyFailure(
        savedProvider.analysisId,
        'Saved Query stopped.',
        true
      );
      closeSavedProvider();
    }
    if (activeAnalysisId)
      CodeMapPanel.currentPanel?.notifyFailure(activeAnalysisId, 'Analysis stopped.', true);
    activeAnalysisId = undefined;
  }

  /** Both the palette and primary action enter the same explicitly selected update. */
  async function updateCurrentSavedIndex(analysisId?: string): Promise<void> {
    const provider = savedProvider;
    if (analysisId && provider?.analysisId !== analysisId) return;
    if (!requireTrustedWorkspace()) {
      notifySavedUpdateState();
      return;
    }
    if (!provider) {
      void vscode.window.showInformationMessage(
        'SharpDeps: Open a saved index before updating it.'
      );
      return;
    }
    if (savedUpdateStop) {
      void vscode.window.showInformationMessage(
        'SharpDeps: A saved index update is still running.'
      );
      notifySavedUpdateState();
      return;
    }
    const stop = new AbortController();
    savedUpdateStop = stop;
    savedUpdateAnalysisId = provider.analysisId;
    savedUpdatePhase = 'selecting';
    notifySavedUpdateState();
    const ticket = requestGeneration,
      version = inputVersion;
    const current = () =>
      savedProvider === provider &&
      requestGeneration === ticket &&
      (vscode.workspace.workspaceFolders ?? []).some(
        (folder) => folder.uri.scheme === 'file' && folder.uri.fsPath === provider.root
      );
    try {
      const result = await updateSavedIndex({
        root: provider.root,
        current,
        stop,
        output,
        onUpdating: () => {
          savedUpdatePhase = 'updating';
          notifySavedUpdateState();
        },
        onCancelling: () => {
          savedUpdatePhase = 'cancelling';
          notifySavedUpdateState();
        }
      });
      if (result && current() && vscode.workspace.isTrusted && !stop.signal.aborted) {
        // The helper has exited/drained; read back the exact committed tuple before swapping.
        await showSavedIndex(vscode.Uri.file(provider.root), result, version);
      }
      savedUpdatePhase = stop.signal.aborted ? 'cancelled' : 'idle';
    } catch (error) {
      savedUpdatePhase = stop.signal.aborted ? 'cancelled' : 'failed';
      output.appendLine(
        error instanceof SavedUpdateError
          ? error.code
          : error instanceof Error
            ? error.message
            : 'Saved update failed.'
      );
      void vscode.window.showWarningMessage(
        error instanceof SavedUpdateError
          ? `SharpDeps: ${error.message}`
          : 'SharpDeps: The saved update could not be confirmed. Refresh the saved view to check its generation; no automatic restore was attempted.'
      );
    } finally {
      if (savedUpdateStop === stop) savedUpdateStop = undefined;
      notifySavedUpdateState();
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
    diagnostics.clear();
    CodeMapPanel.currentPanel?.notifyAnalysis(candidate.analysisId);
  }

  function configureSavedAutoRefresh(): void {
    savedAutoRefresh?.dispose();
    savedAutoRefresh = undefined;
    const launch = savedQueryOptions;
    const config = vscode.workspace.getConfiguration('sharpdeps');
    const cliPath = config.get<string>('savedIndexCliPath', '').trim();
    const enabled = () =>
      vscode.workspace.isTrusted &&
      vscode.workspace.workspaceFolders?.length === 1 &&
      vscode.workspace.workspaceFolders[0].uri.fsPath === launch?.root &&
      vscode.workspace.getConfiguration('sharpdeps').get<boolean>('savedIndexAutoRefresh', false) &&
      vscode.workspace.getConfiguration('sharpdeps').get<string>('resultProvider', 'legacy') ===
        'savedIndex';
    if (
      !launch ||
      !savedProvider ||
      !enabled() ||
      !path.isAbsolute(cliPath) ||
      path.extname(cliPath).toLowerCase() !== '.dll'
    )
      return;
    savedAutoRefresh = new SavedIndexAutoRefresh({
      provider: () => savedProvider,
      captureCurrent: () => {
        const ticket = requestGeneration,
          version = inputVersion;
        return () =>
          enabled() && !savedUpdateStop && requestGeneration === ticket && inputVersion === version;
      },
      readStatus: (signal) => readSavedOwnerStatus({ ...launch, cliPath, signal }),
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
            projectionLimits('type')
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
      store,
      bridge,
      output,
      rootDirectory,
      projectionLimits,
      currentAnalysisId: () => savedProvider?.analysisId ?? store.currentAnalysisId,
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
        return { data: prepared.data, assertCurrent };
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
      targetName: () =>
        store.currentAnalysisId
          ? path.basename(store.getTargetPath(store.currentAnalysisId) ?? '')
          : '',
      saveViewState: (state) => void context.workspaceState.update(VIEW_STATE_KEY, state),
      loadViewState: () => context.workspaceState.get<Record<string, unknown>>(VIEW_STATE_KEY),
      onAnalyze: (mode, profile) => void runAndShow(lastTarget, mode, profile),
      onCancel: cancelAnalysis,
      onDispose: () => {
        cancelAnalysis();
        closeSavedProvider();
      }
    };
  }
  context.subscriptions.push(
    vscode.workspace.onDidGrantWorkspaceTrust(notifySavedUpdateState),
    vscode.window.registerWebviewPanelSerializer(CodeMapPanel.viewType, {
      async deserializeWebviewPanel(panel, state) {
        if (state && typeof state === 'object')
          await context.workspaceState.update(VIEW_STATE_KEY, state);
        CodeMapPanel.restore(panel, context.extensionUri, panelHost());
      }
    })
  );

  const targetWatchers: vscode.Disposable[] = [];
  const affectsInput = (file: string, analysisId: string): boolean => {
    const root = rootDirectory(analysisId);
    if (!root || /[\\/](bin|obj|node_modules|\.git)[\\/]/.test(file)) return false;
    const relative = path.relative(root, file).replace(/\\/g, '/');
    const target = store.getTargetPath(analysisId);
    const report = store.getReport(analysisId);
    return (
      (target !== undefined && path.relative(target, file) === '') ||
      report.projects.some(
        (project) => path.relative(path.resolve(root, project.relativePath), file) === ''
      ) ||
      !!store.documentIdForPath(analysisId, relative) ||
      (!path.isAbsolute(relative) &&
        !relative.startsWith('../') &&
        /\.(cs|csproj|fsproj|vbproj|vcxproj|sln|slnx|slnf|props|targets)$/i.test(file)) ||
      [
        'global.json',
        'Directory.Build.props',
        'Directory.Build.targets',
        'Directory.Packages.props',
        'NuGet.Config'
      ].includes(path.basename(file))
    );
  };
  const changed = (uri: vscode.Uri, reason: 'savedChange' | 'unsavedChange') => {
    if (uri.scheme !== 'file') return;
    const ignoredLegacy = /[\\/](bin|obj|node_modules|\.git)[\\/]/.test(uri.fsPath);
    const saved = savedProvider;
    const savedAffected = saved && affectsSavedInput(saved.root, uri.fsPath);
    if (ignoredLegacy && !savedAffected) return;
    inputVersion++;
    if (savedAffected) {
      saved.markStale(reason);
      CodeMapPanel.currentPanel?.notifyStale(saved.analysisId, reason);
    }
    for (const id of ignoredLegacy ? [] : store.analysisIds) {
      if (affectsInput(uri.fsPath, id)) {
        store.markStale(id);
        CodeMapPanel.currentPanel?.notifyStale(id, reason);
      }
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
  function watchResult(analysisId: string): void {
    targetWatchers.splice(0).forEach((watcher) => watcher.dispose());
    const root = rootDirectory(analysisId)!;
    const directories = new Set([root]);
    const target = store.getTargetPath(analysisId);
    if (target) directories.add(path.dirname(target));
    const report = store.getReport(analysisId);
    for (const project of report.projects) {
      if (project.relativePath.startsWith('../') || path.isAbsolute(project.relativePath))
        directories.add(path.dirname(path.resolve(root, project.relativePath)));
    }
    for (const doc of report.sourceManifest) {
      if (doc.origin === 'userSource' && doc.relativePath.startsWith('..'))
        directories.add(path.dirname(path.resolve(root, doc.relativePath)));
    }
    for (const directory of directories) {
      const watcher = vscode.workspace.createFileSystemWatcher(
        new vscode.RelativePattern(
          directory,
          '**/*.{cs,csproj,fsproj,vbproj,vcxproj,sln,slnx,slnf,props,targets,json,config}'
        )
      );
      targetWatchers.push(
        watcher,
        watcher.onDidCreate((uri) => changed(uri, 'savedChange')),
        watcher.onDidChange((uri) => changed(uri, 'savedChange')),
        watcher.onDidDelete((uri) => changed(uri, 'savedChange'))
      );
    }
    // MSBuild and SDK selection also read configuration above the workspace root.
    for (let ancestor = path.dirname(root); ; ancestor = path.dirname(ancestor)) {
      const watcher = vscode.workspace.createFileSystemWatcher(
        new vscode.RelativePattern(
          ancestor,
          '{global.json,Directory.Build.props,Directory.Build.targets,Directory.Packages.props,NuGet.Config}'
        )
      );
      targetWatchers.push(
        watcher,
        watcher.onDidCreate((uri) => changed(uri, 'savedChange')),
        watcher.onDidChange((uri) => changed(uri, 'savedChange')),
        watcher.onDidDelete((uri) => changed(uri, 'savedChange'))
      );
      if (path.dirname(ancestor) === ancestor) break;
    }
  }
  const configurationWatcher = vscode.workspace.createFileSystemWatcher(
    '**/{global.json,Directory.Build.*,Directory.Packages.props,NuGet.Config}'
  );
  context.subscriptions.push(
    configurationWatcher,
    configurationWatcher.onDidChange((uri) => changed(uri, 'savedChange')),
    configurationWatcher.onDidCreate((uri) => changed(uri, 'savedChange')),
    configurationWatcher.onDidDelete((uri) => changed(uri, 'savedChange')),
    { dispose: () => targetWatchers.splice(0).forEach((watcher) => watcher.dispose()) },
    vscode.workspace.onDidChangeTextDocument((event) => {
      if (event.document.isDirty) changed(event.document.uri, 'unsavedChange');
    }),
    vscode.workspace.onDidSaveTextDocument((document) => changed(document.uri, 'savedChange')),
    vscode.workspace.onDidChangeConfiguration((event) => {
      if (!event.affectsConfiguration('sharpdeps')) return;
      inputVersion++;
      for (const id of store.analysisIds) {
        store.markStale(id);
        CodeMapPanel.currentPanel?.notifyStale(id, 'profileChange');
      }
      if (savedProvider) {
        savedProvider.markStale('profileChange');
        CodeMapPanel.currentPanel?.notifyStale(savedProvider.analysisId, 'profileChange');
      }
      if (
        event.affectsConfiguration('sharpdeps.savedIndexVariant') ||
        event.affectsConfiguration('sharpdeps.dotnetPath')
      ) {
        savedAutoRefresh?.dispose();
        savedAutoRefresh = undefined;
        savedQueryOptions = undefined;
      } else configureSavedAutoRefresh();
    })
  );

  async function showTypeFromEditor(kind: 'dependencies' | 'dependents'): Promise<void> {
    if (savedProvider) {
      void vscode.window.showInformationMessage(
        'SharpDeps: Saved index navigation uses exact search results. Cursor-to-type declarations require the legacy Semantic provider.'
      );
      return;
    }
    const resolution = await resolveTypeAtCursor(store, rootDirectory(), output);
    if (!resolution.ok) {
      // No result, Quick only, or no declaration index: say why and offer to analyze.
      const choice = await vscode.window.showInformationMessage(
        `SharpDeps: ${resolution.reason}`,
        '解析する'
      );
      if (choice === '解析する') {
        await runAndShow(lastTarget, 'semantic');
      }
      return;
    }

    const panel = CodeMapPanel.show(context.extensionUri, panelHost());
    panel.revealEntity(
      resolution.value.typeId,
      {
        kind,
        id: resolution.value.typeId,
        depth: 1
      },
      'type'
    );
    output.appendLine(
      `Revealing ${kind} of ${resolution.value.typeId} in ${
        resolution.value.projectName ?? 'the current analysis'
      }.`
    );
  }

  async function runAndShow(
    requestedTarget?: vscode.Uri,
    requestedMode?: 'quick' | 'semantic',
    profile: ProfileRequest = lastProfile
  ): Promise<void> {
    if (
      !requestedMode &&
      vscode.workspace
        .getConfiguration('sharpdeps')
        .get<'legacy' | 'savedIndex'>('resultProvider', 'legacy') === 'savedIndex'
    ) {
      await showSavedIndex(requestedTarget);
      return;
    }
    if (!requireTrustedWorkspace()) return;
    closePendingSavedClient();
    closeSavedProvider();
    const ticket = ++requestGeneration;
    controller.cancel('superseded');
    const target = await resolveAnalysisTarget(requestedTarget);
    if (!target || ticket !== requestGeneration || !requireTrustedWorkspace()) return;
    const config = vscode.workspace.getConfiguration('sharpdeps');
    const mode = requestedMode ?? config.get<'quick' | 'semantic'>('analysisMode', 'quick');
    const analysisId = `an_${randomBytes(8).toString('hex')}`;
    const versionAtStart = inputVersion;
    activeAnalysisId = analysisId;
    targets.set(analysisId, { targetPath: target.fsPath });
    const panel = CodeMapPanel.show(context.extensionUri, panelHost());
    panel.notifyStarted(analysisId, mode, {
      name: path.basename(target.fsPath),
      relativePath: vscode.workspace.asRelativePath(target)
    });
    diagnostics.clear();
    await vscode.window.withProgress(
      {
        location: vscode.ProgressLocation.Notification,
        title: 'SharpDeps: Analyzing dependencies…',
        cancellable: true
      },
      async (progress, token) => {
        const cancellation = token.onCancellationRequested(cancelAnalysis);
        try {
          const solutionPath = await resolveParentSolution(target.fsPath);
          targets.set(analysisId, { targetPath: target.fsPath, solutionPath });
          const sdkDirectory = path.dirname(solutionPath);
          const dotnet =
            mode === 'semantic'
              ? await ensureSemanticDotnet(sdkDirectory)
              : await ensureDotnet(context);
          const analyzer = locateAnalyzer(context, mode);
          if (
            ticket !== requestGeneration ||
            token.isCancellationRequested ||
            !requireTrustedWorkspace()
          )
            return;
          progress.report({ message: STAGE_LABELS.discover });
          const outcome = await controller.start({
            targetPath: target.fsPath,
            mode,
            analysisId,
            configuration: profile.configuration ?? 'Debug',
            platform: profile.platform ?? undefined,
            projectVariants: profile.projectVariants,
            executable: { dotnetPath: dotnet.dotnetPath, analyzerPath: analyzer.path },
            maxProjects: config.get<number>('maxProjects', 60),
            maxEdges: config.get<number>('maxEdges', 200),
            timeoutMs: config.get<number>('analysisTimeoutSeconds', 180) * 1000
          });
          if (ticket !== requestGeneration) return;
          if (outcome.status !== 'completed' || !outcome.reportPath) {
            panel.notifyFailure(
              analysisId,
              outcome.error ?? 'The analysis did not complete.',
              outcome.status === 'cancelled'
            );
            if (outcome.status !== 'cancelled')
              reportError(new AnalyzerError(outcome.error ?? 'The analysis failed.'), output);
            return;
          }
          lastTarget = target;
          lastMode = mode;
          lastProfile = profile;
          void context.workspaceState.update('sharpdeps.lastTarget', target.fsPath);
          const stored = store.getReport(analysisId);
          if (
            versionAtStart !== inputVersion ||
            vscode.workspace.textDocuments.some(
              (doc) => doc.isDirty && affectsInput(doc.uri.fsPath, analysisId)
            )
          )
            store.markStale(analysisId);
          panel.notifyAnalysis(analysisId);
          watchResult(analysisId);
          if (mode === 'semantic')
            await diagnostics.updateFromStore(store, analysisId, rootDirectory(analysisId));
          else {
            const report = JSON.parse(
              await fs.promises.readFile(
                path.join(path.dirname(outcome.reportPath), 'report.json'),
                'utf8'
              )
            ) as CodeMapReport;
            if (ticket === requestGeneration) diagnostics.update(report, analysisId, 'quick');
          }
          progress.report({ message: `Analyzed ${stored.coverage.analyzed} project(s)` });
          output.appendLine(
            `Analysis ${analysisId}: ${stored.completeness}, ${stored.relations.length} relation(s).`
          );
        } catch (error) {
          if (ticket === requestGeneration) {
            panel.notifyFailure(analysisId, error instanceof Error ? error.message : String(error));
            reportError(error, output);
          }
        } finally {
          cancellation.dispose();
          targets.delete(analysisId);
          if (activeAnalysisId === analysisId) activeAnalysisId = undefined;
        }
      }
    );
  }

  async function showSavedIndex(
    requestedTarget?: vscode.Uri,
    expected?: SavedUpdateResult,
    updateInputVersion?: number
  ): Promise<void> {
    const savedStartVersion = inputVersion;
    const ticket = ++requestGeneration;
    controller.cancel('superseded');
    if (activeAnalysisId) {
      CodeMapPanel.currentPanel?.notifyFailure(
        activeAnalysisId,
        'Analysis stopped for saved Query.',
        true
      );
      activeAnalysisId = undefined;
    }
    closePendingSavedClient();
    const selectedUri =
      requestedTarget ??
      (savedProvider ? vscode.Uri.file(savedProvider.root) : undefined) ??
      lastTarget ??
      vscode.window.activeTextEditor?.document.uri;
    const folders = vscode.workspace.workspaceFolders ?? [];
    const folder =
      (selectedUri ? vscode.workspace.getWorkspaceFolder(selectedUri) : undefined) ??
      (folders.length === 1
        ? folders[0]
        : (
            await vscode.window.showQuickPick(
              folders.map((entry) => ({ label: entry.name, folder: entry })),
              { placeHolder: 'Select the workspace folder with a saved SharpDeps index' }
            )
          )?.folder);
    if (!folder || ticket !== requestGeneration) return;
    let candidate: SavedQueryProvider | undefined;
    try {
      const dotnet = await ensureSavedQueryDotnet();
      if (ticket !== requestGeneration) return;
      const hostPath = path.join(
        context.extensionUri.fsPath,
        'analyzer',
        'bin',
        'query',
        'sharpdeps-query-host.dll'
      );
      const client = new QueryClient({
        dotnetPath: dotnet.dotnetPath,
        hostPath,
        root: folder.uri.fsPath,
        cwd: context.extensionUri.fsPath
      });
      pendingSavedClient = client;
      try {
        candidate = await SavedQueryProvider.create(
          client,
          folder.uri.fsPath,
          vscode.workspace
            .getConfiguration('sharpdeps')
            .get<string>('savedIndexVariant', '')
            .trim() || undefined,
          projectionLimits('type')
        );
      } finally {
        if (pendingSavedClient === client) pendingSavedClient = undefined;
      }
      if (ticket !== requestGeneration) {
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
      CodeMapPanel.show(context.extensionUri, panelHost());
      publishSavedProvider(candidate);
      savedQueryOptions = {
        dotnetPath: dotnet.dotnetPath,
        hostPath,
        root: candidate.root,
        cwd: context.extensionUri.fsPath
      };
      configureSavedAutoRefresh();
      output.appendLine(
        `Read-only saved index: ${candidate.analysisId}. Refresh rereads the saved generation; no analysis is started.`
      );
    } catch (error) {
      if (candidate && savedProvider === candidate) closeSavedProvider();
      else candidate?.dispose();
      if (ticket !== requestGeneration) return;
      if (expected) throw error;
      const previousId = store.currentAnalysisId;
      const previousTarget = previousId ? store.getTargetPath(previousId) : undefined;
      const sameWorkspace =
        previousTarget &&
        vscode.workspace.getWorkspaceFolder(vscode.Uri.file(previousTarget))?.uri.fsPath ===
          folder.uri.fsPath;
      if (
        error instanceof QueryClientError &&
        error.code === 'INDEX_NOT_FOUND' &&
        previousId &&
        sameWorkspace
      ) {
        closeSavedProvider();
        CodeMapPanel.show(context.extensionUri, panelHost()).notifyAnalysis(previousId);
        output.appendLine(
          'No saved index exists. Displaying the retained legacy result read-only; no analyzer fallback was started.'
        );
      } else {
        output.appendLine(error instanceof Error ? error.message : 'Saved Query is unavailable.');
        void vscode.window.showWarningMessage(
          'SharpDeps: The saved index could not be opened. Check the runtime, index and savedIndexVariant setting, or select the legacy provider.'
        );
      }
    }
  }

  context.subscriptions.push(
    vscode.workspace.onDidChangeWorkspaceFolders(() => {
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
    vscode.commands.registerCommand('sharpdeps.showDependencyMap', (uri?: vscode.Uri) =>
      runAndShow(uri)
    ),
    vscode.commands.registerCommand('sharpdeps.refresh', () =>
      vscode.workspace
        .getConfiguration('sharpdeps')
        .get<'legacy' | 'savedIndex'>('resultProvider', 'legacy') === 'savedIndex'
        ? showSavedIndex()
        : runAndShow(lastTarget, lastMode, lastProfile)
    ),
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

  return extensionTestApi(store, context, outputTail);
}

export function deactivate(): void {
  // The controller and output channel are disposed through context.subscriptions.
}

/**
 * Test surface for the end-to-end suite: the analysis ids the store holds and
 * the persisted view state. Nothing here changes behaviour; it only lets an automated
 * run assert what the UI would show.
 */
export function extensionTestApi(
  store: ReportStore,
  context: vscode.ExtensionContext,
  outputTail: string[]
) {
  return {
    getAnalysisIds: () => store.analysisIds,
    getCurrentAnalysisId: () => store.currentAnalysisId,
    getCurrentReport: () =>
      store.currentAnalysisId ? store.getReport(store.currentAnalysisId) : undefined,
    getViewState: () => context.workspaceState.get<Record<string, unknown>>('sharpdeps.viewState'),
    /** Last lines of the SharpDeps output channel, for end-to-end failure reports. */
    getOutputTail: () => [...outputTail]
  };
}

function reportError(err: unknown, output: vscode.OutputChannel): void {
  if (err instanceof DotnetNotAvailableError) {
    output.appendLine(err.message);
    return;
  }

  if (err instanceof AnalyzerError || err instanceof ReportStoreError) {
    output.appendLine(err.message);
    void vscode.window
      .showErrorMessage(`SharpDeps: ${err.message}`, 'Show Output')
      .then((choice) => {
        if (choice === 'Show Output') {
          output.show();
        }
      });
    return;
  }

  const message = err instanceof Error ? err.message : String(err);
  output.appendLine(message);
  void vscode.window.showErrorMessage(`SharpDeps: ${message}`);
}
