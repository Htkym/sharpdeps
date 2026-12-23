import type { Granularity } from './protocolV2';
import * as vscode from 'vscode';
import {
  buildSavedContextExport,
  serializeSavedQueryExport,
  type PreparedSavedExport,
  type SavedExportRequest
} from '../export/savedQueryExport';
import { QueryClientError } from '../analyzer/queryClient';
import { getWebviewHtml } from './html';
import { PROTOCOL_VERSION, validateWebviewMessage } from './protocolV2';
import type { ExportFormat, HostToWebviewMessage, Scope, WebviewToHostMessage } from './protocolV2';
import { restoreViewState, serializeViewState } from '../../media/app/serializer';
import { INITIAL_STATE } from '../../media/app/state';

export interface CodeMapPanelHost {
  bridge: { handle(message: unknown): Promise<HostToWebviewMessage> };
  output: vscode.OutputChannel;
  /** Target name for export file names. */
  targetName: () => string;
  /** Persists the small view state (SD-021). Never starts an analysis. */
  saveViewState: (state: Record<string, unknown>) => void;
  /** Reads the last small view state, if any (SD-021). */
  loadViewState: () => Record<string, unknown> | undefined;
  onAnalyze: () => void;
  /** Stops the running analysis. */
  onCancel: (analysisId?: string) => void;
  onUpdateSavedIndex?: (analysisId: string) => void;
  savedUpdateState?: () => Extract<HostToWebviewMessage, { type: 'savedUpdateState' }> | undefined;
  onDispose?: () => void;
  currentAnalysisId: () => string | undefined;
  savedAnalysisState: (
    analysisId: string
  ) => Extract<HostToWebviewMessage, { type: 'analysisComplete' }> | undefined;
  savedStaleReason?: (
    analysisId: string
  ) => Extract<HostToWebviewMessage, { type: 'stale' }>['reason'] | undefined;
  openSavedSource?: (
    request: Extract<
      WebviewToHostMessage,
      { type: 'openEvidence' | 'openDeclaration' | 'openCandidateDeclaration' }
    >,
    current?: () => boolean
  ) => Promise<void>;
  prepareSavedExport: (request: SavedExportRequest) => PreparedSavedExport;
  dismissCandidateInvestigation?: (
    request: Extract<WebviewToHostMessage, { type: 'dismissCandidateInvestigation' }>
  ) => void;
}

interface SourceOpen {
  request: Extract<
    WebviewToHostMessage,
    { type: 'openEvidence' | 'openDeclaration' | 'openCandidateDeclaration' }
  >;
  revision: number;
  readyEpoch: number;
  state?: Record<string, unknown>;
}

/** Singleton webview panel (an editor tab) that renders the dependency map. */
export class CodeMapPanel {
  public static readonly viewType = 'sharpdeps.codeMap';
  private static current: CodeMapPanel | undefined;

  static get currentPanel(): CodeMapPanel | undefined {
    return CodeMapPanel.current;
  }

  static show(extensionUri: vscode.Uri, host: CodeMapPanelHost): CodeMapPanel {
    const column = vscode.window.activeTextEditor?.viewColumn ?? vscode.ViewColumn.One;
    if (CodeMapPanel.current) {
      if (!CodeMapPanel.current.panel.visible) CodeMapPanel.current.ready = false;
      CodeMapPanel.current.panel.reveal(column);
      return CodeMapPanel.current;
    }

    const panel = vscode.window.createWebviewPanel(CodeMapPanel.viewType, 'SharpDeps', column, {
      enableScripts: true,
      // No command URIs and no form submission from the map; the script only
      // talks through the validated message channel.
      enableCommandUris: false,
      enableForms: false,
      // Restore is verified (serializer + persistence + browser fixture), so the webview
      // is recreated when it is hidden instead of being kept alive.
      retainContextWhenHidden: false,
      localResourceRoots: [vscode.Uri.joinPath(extensionUri, 'media')]
    });

    CodeMapPanel.current = new CodeMapPanel(panel, extensionUri, host);
    return CodeMapPanel.current;
  }

  static restore(
    panel: vscode.WebviewPanel,
    extensionUri: vscode.Uri,
    host: CodeMapPanelHost
  ): CodeMapPanel {
    const current = CodeMapPanel.current;
    if (current) {
      // A late serializer must not replace a panel already opened in this session.
      if (current.panel !== panel) panel.dispose();
      return current;
    }
    panel.webview.options = {
      enableScripts: true,
      enableCommandUris: false,
      enableForms: false,
      localResourceRoots: [vscode.Uri.joinPath(extensionUri, 'media')]
    };
    CodeMapPanel.current = new CodeMapPanel(panel, extensionUri, host);
    return CodeMapPanel.current;
  }

  private readonly panel: vscode.WebviewPanel;
  private readonly disposables: vscode.Disposable[] = [];
  private ready = false;
  private disposed = false;
  private pendingAnalysisId: string | undefined;
  private viewState: Record<string, unknown> | undefined;
  private sourceReturn: SourceOpen | undefined;
  private pendingSourceOpen: SourceOpen | undefined;
  private sourceOpenRunning = false;
  private sourceOpenRevision = 0;
  private readyEpoch = 0;
  private pendingReveal:
    { analysisId: string; entityId: string; scope: Scope; granularity?: Granularity } | undefined;

  private constructor(
    panel: vscode.WebviewPanel,
    extensionUri: vscode.Uri,
    private readonly host: CodeMapPanelHost
  ) {
    this.panel = panel;
    this.viewState = host.loadViewState();
    this.panel.webview.html = getWebviewHtml(this.panel.webview, extensionUri);

    this.panel.onDidDispose(() => this.dispose(), null, this.disposables);
    this.panel.webview.onDidReceiveMessage(
      (message: unknown) => this.onMessage(message),
      null,
      this.disposables
    );
    this.panel.onDidChangeViewState(
      (event) => {
        if (!event.webviewPanel.visible) this.ready = false;
        setPanelActiveContext(event.webviewPanel.active);
      },
      null,
      this.disposables
    );

    setPanelActiveContext(this.panel.active);
  }

  /**
   * Tells the panel which analysis is current. The webview asks for its own projection,
   * so nothing is pushed that the view did not request.
   */
  notifyAnalysis(analysisId: string): void {
    this.pendingAnalysisId = analysisId;
    this.postAnalysisState(analysisId);
  }

  notifyFailure(analysisId: string, message: string, cancelled = false): void {
    this.post({ type: 'analysisFailed', analysisId, message, cancelled });
  }
  notifySavedUpdateState(
    message: Extract<HostToWebviewMessage, { type: 'savedUpdateState' }>
  ): void {
    if (this.ready) this.post(message);
  }
  requestExport(format: ExportFormat, copy?: boolean): void {
    this.post({ type: 'requestExport', format, copy });
  }

  /**
   * Asks the webview to select an entity. The scope is sent with it, so the
   * view requests the projection it needs; nothing is pushed unrequested.
   */
  revealEntity(entityId: string, scope: Scope, granularity?: Granularity): void {
    const analysisId = this.sourceAnalysisId();
    if (!analysisId) {
      void vscode.window.showInformationMessage(
        'SharpDeps: 解析結果がありません。先に解析してください。'
      );
      return;
    }

    this.pendingReveal = { analysisId, entityId, scope, granularity };
    this.flushReveal();
  }

  private flushReveal(): void {
    if (!this.ready || !this.pendingReveal) {
      return;
    }

    const reveal = this.pendingReveal;
    this.pendingReveal = undefined;
    this.post({
      type: 'reveal',
      analysisId: reveal.analysisId,
      entityId: reveal.entityId,
      scope: reveal.scope,
      granularity: reveal.granularity
    });
  }

  private flushSourceReturn(): void {
    if (!this.ready) return;
    const selection = this.sourceReturn;
    this.sourceReturn = undefined;
    if (!selection || !this.sourceOpenCurrent(selection)) return;
    const request = selection.request;
    if (selection.state && request.returnUi) {
      this.post({
        type: 'sourceReturn',
        requestId: request.requestId,
        analysisId: request.analysisId,
        state: selection.state,
        ui: request.returnUi
      });
      return;
    }
    // Keep the declaration-only fallback for older webviews without navigation context.
    if (request.type !== 'openDeclaration') return;
    this.post({
      type: 'reveal',
      analysisId: request.analysisId,
      entityId: request.entityId,
      scope: { kind: 'root' },
      granularity: 'type'
    });
  }

  private sourceAnalysisId(): string | undefined {
    return this.host.currentAnalysisId();
  }

  private sourceOpenCurrent(open: SourceOpen): boolean {
    return (
      !this.disposed &&
      open.revision === this.sourceOpenRevision &&
      open.request.analysisId === this.sourceAnalysisId()
    );
  }

  private queueSourceOpen(request: SourceOpen['request']): void {
    this.sourceReturn = undefined;
    const open: SourceOpen = {
      request: structuredClone(request),
      revision: ++this.sourceOpenRevision,
      readyEpoch: this.readyEpoch,
      ...(request.returnUi && this.viewState ? { state: structuredClone(this.viewState) } : {})
    };
    // Only the latest waiting request is retained. Serial editor operations ensure
    // an already-started showTextDocument cannot finish after the newer editor open.
    this.pendingSourceOpen = open;
    void this.drainSourceOpens();
  }

  private async drainSourceOpens(): Promise<void> {
    if (this.sourceOpenRunning) return;
    this.sourceOpenRunning = true;
    try {
      while (this.pendingSourceOpen && !this.disposed) {
        const open = this.pendingSourceOpen;
        this.pendingSourceOpen = undefined;
        if (!this.sourceOpenCurrent(open)) continue;
        try {
          const current = () => this.sourceOpenCurrent(open);
          const request = open.request;
          if (!this.host.savedAnalysisState(request.analysisId) || !this.host.openSavedSource)
            throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
          await this.host.openSavedSource(request, current);
          if (current()) {
            this.sourceReturn = open;
            // A recreated webview may handshake before the asynchronous opener completes.
            if (this.ready && this.panel.visible && this.readyEpoch > open.readyEpoch)
              this.flushSourceReturn();
          }
        } catch (error: unknown) {
          if (this.sourceOpenCurrent(open))
            this.post({
              type: 'error',
              analysisId: open.request.analysisId,
              requestId: open.request.requestId,
              code: 'QUERY_SOURCE_OPEN_FAILED',
              message: error instanceof Error ? error.message : 'The source could not be opened.'
            });
        }
      }
    } finally {
      this.sourceOpenRunning = false;
    }
  }

  private onMessage(message: unknown): void {
    const validation = validateWebviewMessage(message);
    if (!validation.ok) {
      this.post({
        type: 'error',
        code:
          validation.code === 'unknownType' ? 'protocol.unknownType' : 'protocol.invalidMessage',
        message: validation.errors.join('; ')
      });
      return;
    }

    const request = validation.value;
    if (request.type === 'dismissCandidateInvestigation') {
      try {
        if (
          !this.host.savedAnalysisState(request.analysisId) ||
          request.analysisId !== this.host.currentAnalysisId() ||
          !this.host.dismissCandidateInvestigation
        )
          throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
        this.host.dismissCandidateInvestigation(request);
      } catch (error) {
        this.post({
          type: 'error',
          requestId: request.requestId,
          analysisId: request.analysisId,
          code: error instanceof QueryClientError ? error.code : 'QUERY_CANDIDATE_EXPIRED',
          message:
            error instanceof Error
              ? error.message
              : 'The declaration investigation is no longer current.'
        });
      }
      return;
    }
    if (request.type === 'sourceReturnDismissed') {
      if (request.analysisId === this.sourceAnalysisId()) {
        this.sourceOpenRevision++;
        this.sourceReturn = undefined;
        this.pendingSourceOpen = undefined;
      }
      return;
    }
    if (
      (request.type === 'copyContext' || request.type === 'export') &&
      request.analysisId !== this.host.currentAnalysisId()
    ) {
      this.post({
        type: 'error',
        requestId: request.requestId,
        analysisId: request.analysisId,
        code: 'QUERY_ANALYSIS_EXPIRED',
        message: 'The displayed result is no longer current.'
      });
      return;
    }
    switch (request.type) {
      case 'ready':
        this.ready = true;
        this.readyEpoch++;
        this.postViewState();
        void this.host.bridge
          .handle({ type: 'ready', protocolVersion: PROTOCOL_VERSION })
          .then((response) => this.post(response));
        if (this.pendingAnalysisId) this.postAnalysisState(this.pendingAnalysisId);
        this.flushSourceReturn();
        this.flushReveal();
        return;
      case 'analyze':
        this.host.onAnalyze();
        return;
      case 'persistViewState': {
        const restored = restoreViewState(request.viewState);
        this.viewState = serializeViewState(
          {
            ...INITIAL_STATE,
            ...restored.state
          },
          restored.state.camera ?? undefined
        ) as unknown as Record<string, unknown>;
        this.host.saveViewState(this.viewState);
        return;
      }
      case 'cancelAnalysis':
        this.host.onCancel(request.analysisId);
        return;
      case 'updateSavedIndex':
        this.host.onUpdateSavedIndex?.(request.analysisId);
        return;
      case 'openEvidence':
      case 'openDeclaration':
      case 'openCandidateDeclaration':
        this.queueSourceOpen(request);
        return;
      case 'copyContext':
      case 'export':
        void this.outputSavedExport(request);
        return;
      default: {
        const analysisId = 'analysisId' in request ? request.analysisId : undefined;
        const current = () =>
          !this.disposed && (!analysisId || analysisId === this.sourceAnalysisId());
        void this.host.bridge.handle(request).then(
          (response) => {
            if (current()) this.post(response);
          },
          (error: unknown) => {
            if (current())
              this.post({
                type: 'error',
                code: 'bridge.failed',
                message: error instanceof Error ? error.message : String(error)
              });
          }
        );
      }
    }
  }

  /** Notifies the webview that the registered result is out of date (SD-021). */
  notifyStale(
    analysisId: string,
    reason: 'unsavedChange' | 'savedChange' | 'profileChange' | 'unknown',
    relativePaths?: string[]
  ): void {
    this.post({ type: 'stale', analysisId, reason, relativePaths });
  }

  private async outputSavedExport(request: SavedExportRequest): Promise<void> {
    try {
      const prepared = this.host.prepareSavedExport(request);
      const assertCurrent = (): void => {
        if (this.disposed || this.host.currentAnalysisId() !== request.analysisId)
          throw new QueryClientError('QUERY_ANALYSIS_EXPIRED');
        prepared.assertCurrent();
      };
      const format = request.type === 'copyContext' ? 'context' : request.format;
      const image =
        request.type === 'export' && (format === 'png' || format === 'svg')
          ? request.data
          : undefined;
      const text =
        image ??
        (format === 'context'
          ? buildSavedContextExport(prepared.data)
          : format === 'mermaid'
            ? prepared.mermaid
            : serializeSavedQueryExport(prepared.data));
      if (!text) throw new QueryClientError('QUERY_EXPORT_FORMAT_UNSUPPORTED');
      if (format === 'context' || (request.type === 'export' && request.copy)) {
        assertCurrent();
        await vscode.env.clipboard.writeText(text);
        void vscode.window.showInformationMessage('SharpDeps: Copied the saved selection.');
        return;
      }
      const extension = format === 'mermaid' ? 'mmd' : format;
      const uri = await vscode.window.showSaveDialog({
        defaultUri: vscode.Uri.file(
          (this.host.targetName() || 'sharpdeps') + '-selection.' + extension
        ),
        filters: { ['SharpDeps ' + format.toUpperCase()]: [extension] }
      });
      if (!uri) return;
      if (uri.scheme !== 'file' || uri.authority || /^[/\\]{2}/.test(uri.fsPath))
        throw new QueryClientError('QUERY_EXPORT_LOCAL_FILE_REQUIRED');
      const bytes =
        format === 'png'
          ? Buffer.from(text.slice('data:image/png;base64,'.length), 'base64')
          : Buffer.from(text, 'utf8');
      assertCurrent();
      await vscode.workspace.fs.writeFile(uri, bytes);
      void vscode.window.showInformationMessage('SharpDeps: Saved the current selection.');
    } catch (error) {
      this.post({
        type: 'error',
        requestId: request.requestId,
        analysisId: request.analysisId,
        code: error instanceof QueryClientError ? error.code : 'QUERY_EXPORT_FAILED',
        message:
          error instanceof QueryClientError
            ? error.message
            : 'The saved result could not be exported.'
      });
    }
  }

  copyMermaid(): void {
    this.requestExport('mermaid', true);
  }

  /** Restores the last small state when the webview asks (SD-021). */
  private postViewState(): void {
    const state = this.viewState ?? this.host.loadViewState();
    if (state) {
      this.post({ type: 'viewState', state });
    }
  }

  private postAnalysisState(analysisId: string): void {
    if (!this.ready) {
      return;
    }

    try {
      const saved = this.host.savedAnalysisState(analysisId);
      if (saved) {
        this.post(saved);
        const reason = this.host.savedStaleReason?.(analysisId);
        if (reason) this.notifyStale(analysisId, reason);
        const updateState = this.host.savedUpdateState?.();
        if (updateState?.analysisId === analysisId) this.post(updateState);
        return;
      }
      this.notifyStale(analysisId, 'unknown');
    } catch (error) {
      this.host.output.appendLine(
        `The result of ${analysisId} is no longer available: ${
          error instanceof Error ? error.message : String(error)
        }`
      );
      this.post({
        type: 'stale',
        analysisId,
        reason: 'unknown'
      });
    }
  }

  private post(message: HostToWebviewMessage): void {
    void this.panel.webview.postMessage(message);
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    this.sourceOpenRevision++;
    this.sourceReturn = undefined;
    this.pendingSourceOpen = undefined;
    const ownsCurrent = CodeMapPanel.current === this;
    if (ownsCurrent) {
      CodeMapPanel.current = undefined;
      setPanelActiveContext(false);
    }
    try {
      if (ownsCurrent) this.host.onDispose?.();
    } finally {
      this.panel.dispose();
      while (this.disposables.length) {
        this.disposables.pop()?.dispose();
      }
    }
  }
}

function setPanelActiveContext(active: boolean): void {
  void vscode.commands.executeCommand('setContext', 'sharpdeps.panelActive', active);
}
