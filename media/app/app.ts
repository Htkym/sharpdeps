//
// Rendering is one-directional: the state is the source of truth, the DOM is derived
// from it, and user gestures only dispatch actions. Every state the plan requires
// (no target, analyzing, complete, partial, failed, stale, filtered-to-empty) has an
// explicit rendering, so none of them looks like "no dependencies".

import { buildShell, type NavTab, type ShellElements } from '../components/shell';
import { projectKindColor } from '../graph/projectionAdapter';
import { renderEntityTable } from '../components/entityTable';
import { createGraphView, type GraphView } from '../components/graphView';
import {
  renderInspector,
  type InspectorEdgeOptions,
  type InspectorEntityOptions
} from '../components/inspector';
import { resolveShortcut } from './shortcuts';
import { translate, translator, type Translator } from './i18n';
import type { SortState } from './query';
import type { EntitySummary, Projection, QueryResultMetadata } from '../../src/view/protocolV2';
import type { SourceReturnUi } from '../../src/view/protocolV2';
import {
  buildNavigationTree,
  renderNavigationTree,
  type NavigationTreeNode
} from '../components/navigationPane';
import {
  INITIAL_STATE,
  queryResultSummary,
  selectBreadcrumbs,
  selectSearchPresentation,
  selectStatusFooter,
  selectStatusMessage,
  selectPrimaryAction,
  selectTableRows,
  selectVisibleData,
  viewReducer,
  type ViewAction,
  type ViewState
} from './state';

export interface ViewerApp {
  dispatch(action: ViewAction): void;
  getState(): ViewState;
  elements: ShellElements;
  captureSourceReturn(focus: SourceReturnUi['focus'], id: string): SourceReturnUi;
  acceptsSourceReturn(): boolean;
  searchRestoreTarget(): number | undefined;
  export(format: 'mermaid' | 'svg' | 'png' | 'json', copy?: boolean): Promise<void>;
}

export interface ViewerAppOptions {
  /** Called for actions the host must perform (analyze, stop, export, copy). */
  onHostAction?: (action: ViewAction) => void;
  /** Called after each render so the host can mirror derived values (pane widths). */
  onStateChanged?: (state: ViewState) => void;
  /** Export of the current selection (SD-022). Image formats carry the rendered data. */
  onExport?: (format: 'mermaid' | 'svg' | 'png' | 'json', data?: string, copy?: boolean) => void;
  /** Copy of the evidence-backed context (SD-022). Nothing is sent anywhere. */
  onCopyContext?: () => void;
  /** Opens one evidence record in the editor (SD-019/SD-024). */
  onOpenEvidence?: (evidenceId: string) => void;
  onOpenDeclaration?: (entityId: string) => void;
  onSourceReturnDismissed?: () => void;
  onInvestigateCandidate?: (originId: string) => void;
  onDismissCandidateInvestigation?: (originId: string, analysisId?: string) => void;
  onOpenCandidateDeclaration?: (originId: string, capabilityId: string) => void;
  /**
   * Resource URI of the ELK layout worker. Without it (or when the worker fails) the
   * table stays available and the graph shows why it is missing.
   */
  workerUrl?: string;
}

export function createViewerApp(root: HTMLElement, options: ViewerAppOptions = {}): ViewerApp {
  let state: ViewState = INITIAL_STATE;
  const tr: Translator = (message, ...values) => translate(state.language, message, ...values);
  let activeTab: NavTab = 'structure';
  /** Tree expansion is a transient UI detail; it is not part of the persisted state. */
  const expandedTreeNodes = new Set<string>();
  const graphRuntime: { view?: GraphView; error?: string } = {};
  /** Focus returns here when the inspector drawer closes (SD-024). */
  let inspectorReturnFocus: HTMLElement | SVGElement | undefined;
  let inspectorWasOpen = false;
  let pendingSourceUi: { pin: string; ui: SourceReturnUi } | undefined;
  let pendingBackFocus: { pin: string; entityId?: string; count: number } | undefined;
  let sourceReturnInteracted = false;
  const interruptSourceReturn = () => {
    pendingBackFocus = undefined;
    sourceReturnInteracted = true;
    pendingSourceUi = undefined;
    options.onSourceReturnDismissed?.();
  };
  for (const event of ['pointerdown', 'keydown', 'wheel'])
    root.addEventListener(event, interruptSourceReturn, { capture: true, passive: true });

  const elements = buildShell(root, {
    onLanguageToggled: () =>
      dispatch({ type: 'languageChanged', language: state.language === 'en' ? 'ja' : 'en' }),
    onCancelLayout: () => graphRuntime.view?.cancelLayout(),
    onRetryLayout: () => graphRuntime.view?.retryLayout(),
    onZoom: (zoom) => {
      const view = graphView();
      if (!view) return;
      if (zoom === 'fit') view.fit();
      else
        view.zoomBy(
          zoom === 'in' ? 1.2 : zoom === 'out' ? 1 / 1.2 : zoom / view.cameraState().zoom
        );
    },
    onLayout: (layout) => dispatch({ type: 'layoutChanged', layout }),
    onImageOptions: (options) => dispatch({ type: 'imageOptionsChanged', options }),
    onMode: (mode) => dispatch({ type: 'modeChanged', mode }),
    onProfile: (profile) =>
      dispatch({ type: 'profileChanged', profile: { ...state.profile, ...profile } }),
    onFilters: (filters) => {
      const saved = !!state.queryMetadata;
      dispatch({
        type: 'filtersChanged',
        filters: saved
          ? {
              ...(filters.resultKinds ? { resultKinds: filters.resultKinds } : {}),
              includeExternal: filters.includeExternal !== false
            }
          : filters
      });
      if (saved) {
        dispatch({ type: 'searchStarted', query: state.search });
        options.onHostAction?.({ type: 'searchStarted', query: state.search });
      }
    },
    onBack: () => {
      dispatch({ type: 'historyBack' });
      if (state.camera) graphRuntime.view?.applyCamera(state.camera);
    },
    onDepth: (depth) => dispatch({ type: 'scopeChanged', scope: { ...state.scope, depth } }),
    onAnalyze: () => {
      const action = selectPrimaryAction(state);
      if (action.disabled) return;
      options.onHostAction?.(
        action.intent === 'cancel'
          ? { type: 'analysisFailed', message: 'stop requested', cancelled: true }
          : action.intent === 'updateSavedIndex'
            ? { type: 'savedUpdateRequested' }
            : { type: 'analyzeStarted', analysisId: '', mode: state.mode }
      );
    },
    onGranularity: (granularity) => dispatch({ type: 'granularityChanged', granularity }),
    onViewKind: (viewKind) => dispatch({ type: 'viewKindChanged', viewKind }),
    onSearch: (search) => {
      dispatch({ type: 'searchChanged', search });
      // Search uses the full host index rather than the bounded projection.
      options.onHostAction?.({ type: 'searchStarted', query: search });
    },
    onExport: (format) => void exportCurrent(format),
    onCopyContext: () =>
      state.queryMetadata && (!state.projection || !state.projectionRequestId)
        ? dispatch({
            type: 'errorRaised',
            code: 'query.unsupportedOperation',
            message: tr('This operation is unavailable for saved index.')
          })
        : options.onCopyContext?.(),
    onNavTab: (tab) => {
      activeTab = tab;
      render();
    },
    onSelectionCleared: () => dispatch({ type: 'selectionCleared' }),
    onInspectorToggled: () => dispatch({ type: 'inspectorToggled' }),
    onPaneResized: (pane, width) => dispatch({ type: 'paneResized', pane, width })
  });

  // Shell children emit intent as events; the app turns them into state changes.
  elements.navPaneBody.addEventListener('sd-select', (event) => {
    const detail = (event as CustomEvent<{ entityId: string }>).detail;
    if (detail?.entityId) {
      const entity = Object.values(state.tree)
        .flatMap((page) => page.items)
        .find((item) => item.id === detail.entityId);
      if (state.queryMetadata && entity && entity.granularity !== 'type')
        dispatch({
          type: 'revealRequested',
          entityId: entity.id,
          scope: { kind: entity.granularity, id: entity.id, depth: 1 },
          granularity: entity.granularity === 'project' ? 'namespace' : 'type'
        });
      else dispatch({ type: 'entitySelected', entityId: detail.entityId });
    }
  });
  elements.navPaneBody.addEventListener('sd-search-more', () => {
    if (!state.queryMetadata || !state.searchResults.nextCursor || state.searchResults.pending)
      return;
    dispatch({ type: 'searchPageRequested' });
    options.onHostAction?.({ type: 'searchPageRequested' });
  });

  elements.navPaneBody.addEventListener('sd-show-temporary', (event) => {
    const detail = (event as CustomEvent<{ entityId: string }>).detail;
    if (detail?.entityId) {
      const entity = state.searchResults.items.find((item) => item.id === detail.entityId);
      if (entity && entity.granularity !== state.granularity)
        dispatch({ type: 'granularityChanged', granularity: entity.granularity });
      dispatch({ type: 'temporaryDisplayAdded', entityId: detail.entityId });
      dispatch({ type: 'entitySelected', entityId: detail.entityId });
    }
  });

  elements.navPaneBody.addEventListener('sd-hide-temporary', () =>
    dispatch({ type: 'temporaryDisplayCleared' })
  );

  elements.mapHost.addEventListener('sd-sort', (event) => {
    const detail = (event as CustomEvent<{ key: SortState['key'] }>).detail;
    if (detail?.key) {
      dispatch({ type: 'tableSortChanged', key: detail.key });
    }
  });

  elements.mapHost.addEventListener('sd-page', (event) => {
    const detail = (event as CustomEvent<{ page: number }>).detail;
    if (typeof detail?.page === 'number') {
      dispatch({ type: 'tablePageChanged', page: detail.page });
    }
  });

  elements.mapHost.addEventListener('sd-activate', (event) => {
    const detail = (event as CustomEvent<{ entityId: string }>).detail;
    if (detail?.entityId) {
      drillDown(detail.entityId);
    }
  });

  elements.mapHost.addEventListener('sd-reset-filters', () => {
    dispatch({ type: 'searchChanged', search: '' });
    dispatch({ type: 'filtersChanged', filters: {} });
  });
  elements.mapHost.addEventListener('sd-select', (event) => {
    const entityId = (event as CustomEvent<{ entityId: string }>).detail?.entityId;
    if (entityId) dispatch({ type: 'entitySelected', entityId });
  });

  function drillDown(entityId: string): void {
    const entity =
      state.projection?.nodes.find((node) => node.id === entityId) ??
      state.searchResults.items.find((node) => node.id === entityId) ??
      (state.details?.entityId === entityId ? state.details.entity : undefined);
    if (!entity) return;
    if (state.queryMetadata && entity.certainty !== 'Resolved') {
      dispatch({
        type: 'errorRaised',
        code: 'query.candidateLeaf',
        message: tr(
          'Candidates and unresolved relations are leaves; they do not prove further resolved paths.'
        )
      });
      return;
    }
    dispatch({
      type: 'revealRequested',
      entityId,
      granularity: entity.granularity === 'project' ? 'namespace' : 'type',
      scope: {
        kind: entity.granularity === 'type' ? 'dependencies' : entity.granularity,
        id: entityId,
        depth: 1
      }
    });
  }

  async function exportCurrent(
    format: 'mermaid' | 'svg' | 'png' | 'json',
    copy?: boolean
  ): Promise<void> {
    if (state.queryMetadata && (!state.projection || !state.projectionRequestId)) {
      dispatch({
        type: 'errorRaised',
        code: 'query.unsupportedOperation',
        message: tr('This operation is unavailable for saved index.')
      });
      return;
    }
    const projection = state.projection;
    const pin = state.projectionRequestId;
    try {
      if (format === 'svg' || format === 'png') {
        const view = graphView();
        if (!view || !state.projection) throw new Error(tr('No graph is available to export.'));
        const visible = selectVisibleData(state);
        view.setLanguage(state.language);
        view.setLayout(state.layout);
        await view.update(
          { ...state.projection, nodes: visible.nodes, edges: visible.edges },
          scopeLabel(state)
        );
        if (projection !== state.projection || pin !== state.projectionRequestId) return;
        const notes = imageMetadata(state);
        const data = format === 'svg' ? view.exportSvg(notes) : await view.exportPng(notes);
        if (!data)
          throw new Error(tr('The layout is not ready. Try again after the graph appears.'));
        if (projection === state.projection && pin === state.projectionRequestId)
          options.onExport?.(format, data);
      } else options.onExport?.(format, undefined, copy);
    } catch (error) {
      dispatch({ type: 'errorRaised', code: 'export.failed', message: String(error) });
    }
  }

  function dispatch(action: ViewAction): void {
    const previousInvestigation = state.candidateInvestigation;
    const previousAnalysisId = state.analysisId;
    if (action.type === 'analyzeStarted' || action.type === 'analysisComplete')
      pendingSourceUi = undefined;
    if (action.type === 'sourceReturned') {
      const pin = sourceReturnPin();
      if (sourceReturnInteracted || !pin) return;
      pendingSourceUi = { pin, ui: action.ui };
      activeTab = action.ui.navTab;
    }
    if (action.type === 'historyBack') {
      const previous = state.history.at(-1);
      const pin = sourceReturnPin();
      pendingBackFocus =
        state.queryMetadata && previous && pin
          ? { pin, entityId: previous.selectionId, count: previous.searchCount ?? 0 }
          : undefined;
    }
    const next = viewReducer(state, action);
    if (next === state) {
      return;
    }

    state = next;
    if (
      pendingBackFocus &&
      (pendingBackFocus.pin !== sourceReturnPin() ||
        pendingBackFocus.entityId !== state.selection.entityId ||
        action.type === 'sourceReturned')
    )
      pendingBackFocus = undefined;
    if (
      previousInvestigation &&
      state.candidateInvestigation?.originId !== previousInvestigation.originId
    )
      options.onDismissCandidateInvestigation?.(previousInvestigation.originId, previousAnalysisId);
    if (pendingSourceUi && pendingSourceUi.pin !== sourceReturnPin()) pendingSourceUi = undefined;
    if (action.type === 'sourceReturned' && state.camera)
      graphRuntime.view?.applyCamera(state.camera);
    if (action.type === 'paneResized' || action.type === 'cameraChanged') {
      // Only pane CSS widths and persistence change; keep the inspector's DOM,
      // scroll position and expanded sections intact throughout the drag.
      if (action.type === 'cameraChanged') renderTopBar(elements, state);
      options.onStateChanged?.(state);
      return;
    }
    render();
  }

  /**
   * Keyboard path through the whole flow: search, view switch, selection,
   * inspector close, and graph zoom, all without a mouse.
   */
  window.addEventListener('keydown', (event) => {
    // Escape first dismisses a native popover without clearing the graph selection.
    if (event.key === 'Escape' && elements.root.querySelector(':popover-open')) return;
    const target = event.target as HTMLElement | null;
    const typing =
      target instanceof HTMLInputElement ||
      target instanceof HTMLTextAreaElement ||
      target instanceof HTMLSelectElement ||
      target?.isContentEditable === true;

    const action = resolveShortcut(event, {
      typing,
      inspectorOpen: state.inspectorOpen,
      // The event target may be window/document for programmatic keys: only an Element
      // can be inside the graph.
      graphFocused: target instanceof Element && target.closest('.sd-graph-host') !== null
    });
    if (!action) {
      return;
    }

    switch (action.type) {
      case 'focusSearch':
        event.preventDefault();
        elements.searchInput.focus();
        elements.searchInput.select();
        return;
      case 'viewKind':
        event.preventDefault();
        dispatch({ type: 'viewKindChanged', viewKind: action.viewKind });
        return;
      case 'clearSelection':
        dispatch({ type: 'selectionCleared' });
        return;
      case 'closeInspector':
        event.preventDefault();
        dispatch({ type: 'inspectorClosed' });
        return;
      case 'zoom': {
        const view = graphRuntime.view;
        if (!view) {
          return;
        }

        event.preventDefault();
        if (action.direction === 'fit') {
          view.fit();
        } else {
          view.zoomBy(action.direction === 'in' ? 1.2 : 1 / 1.2);
        }
      }
    }
  });

  function render(): void {
    renderTopBar(elements, state);
    renderError(elements, state);
    renderNavigation(elements, state, activeTab, {
      expanded: expandedTreeNodes,
      rerender: render,
      dispatch,
      requestTree: (parentId, granularity, cursor) =>
        options.onHostAction?.({ type: 'treeRequested', parentId, granularity, cursor })
    });
    renderCenter(elements, state, graphView, () => graphRuntime.error);
    renderDetails();
    elements.footer.textContent = selectStatusFooter(state);
    options.onStateChanged?.(state);
    restoreSourceUiWhenReady();
    restoreBackFocusWhenReady();
  }

  function restoreBackFocusWhenReady(): void {
    const ticket = pendingBackFocus;
    if (!ticket || !state.projection || ticket.pin !== sourceReturnPin()) return;
    if (
      state.searchResults.pending ||
      (state.searchResults.items.length < ticket.count && state.searchResults.nextCursor)
    )
      return;
    const row = [
      ...elements.mapHost.querySelectorAll<HTMLElement>('.sd-table tbody tr[data-entity-id]')
    ].find((item) => item.dataset.entityId === ticket.entityId);
    if (!row) {
      pendingBackFocus = undefined;
      return;
    }
    requestAnimationFrame(() => {
      if (pendingBackFocus !== ticket || ticket.pin !== sourceReturnPin() || !row.isConnected)
        return;
      pendingBackFocus = undefined;
      row.focus();
    });
  }

  function sourceReturnPin(): string | undefined {
    const metadata = state.queryMetadata;
    if (!state.analysisId || state.runningAnalysisId || state.status === 'analyzing')
      return undefined;
    return metadata
      ? JSON.stringify([
          state.analysisId,
          metadata.workspaceId,
          metadata.snapshotId,
          metadata.generation,
          [...metadata.variantIds].sort()
        ])
      : JSON.stringify(['report-v2', state.analysisId]);
  }

  function currentSourceUi(): SourceReturnUi | undefined {
    return pendingSourceUi && pendingSourceUi.pin === sourceReturnPin()
      ? pendingSourceUi.ui
      : undefined;
  }

  function restoreSourceUiWhenReady(): void {
    const ticket = pendingSourceUi;
    const ui = currentSourceUi();
    if (
      !ui ||
      sourceReturnInteracted ||
      !state.projection ||
      !state.tree.root ||
      (state.selection.entityId && state.details?.entityId !== state.selection.entityId) ||
      (state.selection.relationId && state.evidence?.relationId !== state.selection.relationId) ||
      state.searchResults.pending ||
      state.searchResults.query !== state.search ||
      (state.searchResults.items.length < (ui.searchCount ?? 0) && state.searchResults.nextCursor)
    )
      return;
    const button = [
      ...elements.inspectorBody.querySelectorAll<HTMLButtonElement>('button[data-source-return]')
    ].find(
      (item) =>
        item.dataset.sourceReturn === ui.focus && item.dataset.sourceId === ui.id && !item.disabled
    );
    if (!button) return;
    requestAnimationFrame(() => {
      if (
        pendingSourceUi !== ticket ||
        currentSourceUi() !== ui ||
        sourceReturnInteracted ||
        !button.isConnected
      )
        return;
      pendingSourceUi = undefined;
      button.focus({ preventScroll: true });
      elements.navPaneBody.scrollTop = ui.scroll.navigation;
      elements.inspectorBody.scrollTop = ui.scroll.inspector;
      elements.mapHost.scrollTop = ui.scroll.map;
    });
  }

  function renderDetails(): void {
    // Opening remembers the trigger; closing gives the focus back to it, so a keyboard
    // user never lands at the top of the page.
    if (state.inspectorOpen && !inspectorWasOpen) {
      inspectorReturnFocus =
        document.activeElement instanceof HTMLElement ||
        document.activeElement instanceof SVGElement
          ? document.activeElement
          : undefined;
    } else if (!state.inspectorOpen && inspectorWasOpen) {
      const currentTrigger = inspectorReturnFocus?.isConnected
        ? inspectorReturnFocus
        : [...elements.navPaneBody.querySelectorAll<HTMLButtonElement>('.sd-node-item')].find(
            (button) =>
              !!inspectorReturnFocus?.dataset.entityId &&
              button.dataset.entityId === inspectorReturnFocus.dataset.entityId
          );
      (currentTrigger ?? elements.inspectorToggle).focus();
      inspectorReturnFocus = undefined;
    }

    inspectorWasOpen = state.inspectorOpen;
    elements.inspectorPane.classList.toggle('open', state.inspectorOpen);
    elements.root.classList.toggle('inspector-open', state.inspectorOpen);
    elements.inspectorToggle.setAttribute('aria-expanded', state.inspectorOpen ? 'true' : 'false');

    const projection = state.projection;
    const selectedEdgeId = state.selection.relationId;
    const selectedEntityId = state.selection.entityId;
    if (state.queryMetadata) {
      renderSavedQueryInspector(elements, state, dispatch, options);
      return;
    }

    let edge: InspectorEdgeOptions | undefined;
    if (selectedEdgeId) {
      const relation = projection?.edges.find(
        (entry) =>
          entry.id === selectedEdgeId || entry.underlyingRelationIds?.includes(selectedEdgeId)
      );
      const nameOf = (id: string | undefined): string =>
        projection?.nodes.find((node) => node.id === id)?.name ?? id ?? '?';
      edge = {
        id: selectedEdgeId,
        edge: relation,
        sourceName: nameOf(relation?.sourceId),
        targetName: nameOf(relation?.targetId),
        evidence: state.evidence?.relationId === selectedEdgeId ? state.evidence : null
      };
    }

    let entity: InspectorEntityOptions | undefined;
    if (selectedEntityId) {
      const details = state.details?.entityId === selectedEntityId ? state.details : undefined;
      entity = {
        id: selectedEntityId,
        summary: details?.entity ?? projection?.nodes.find((node) => node.id === selectedEntityId),
        dependencies: details?.dependencies,
        dependents: details?.dependents,
        edges: projection?.edges.filter(
          (entry) => entry.sourceId === selectedEntityId || entry.targetId === selectedEntityId
        ),
        pending: !details
      };
    }

    renderInspector(elements.inspectorTitle, elements.inspectorBody, {
      language: state.language,
      edge,
      entity,
      limitations: state.limitations,
      mode: state.resultMode ?? state.mode,
      onSelectEntity: (entityId) => dispatch({ type: 'entitySelected', entityId }),
      onLoadMoreEvidence: () => dispatch({ type: 'evidencePageRequested' }),
      onCopyReference: (reference) => void copyReference(reference),
      onOpenEvidence: (evidenceId) => options.onOpenEvidence?.(evidenceId),
      onOpenDeclaration: (entityId) => options.onOpenDeclaration?.(entityId),
      onSelectRelation: (relationId) => dispatch({ type: 'relationSelected', relationId }),
      onExplore: (kind, entityId) =>
        dispatch({ type: 'revealRequested', entityId, scope: { kind, id: entityId, depth: 1 } }),
      onDrillDown: drillDown
    });
  }

  async function copyReference(reference: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(reference);
      elements.inspectorBody.append(message(tr('Copied: {0}', reference), 'sd-note'));
    } catch {
      // A failed copy must not look like a success; the text is shown so it can be
      // selected manually.
      elements.inspectorBody.append(
        message(tr('Copy failed. {0}', reference), 'sd-note sd-note-warning')
      );
    }
  }

  const app: ViewerApp = {
    dispatch,
    getState: () => state,
    elements,
    export: exportCurrent,
    acceptsSourceReturn: () => !sourceReturnInteracted,
    searchRestoreTarget: () => currentSourceUi()?.searchCount ?? pendingBackFocus?.count,
    captureSourceReturn: (focus, id) => {
      if (graphRuntime.view)
        dispatch({ type: 'cameraChanged', camera: graphRuntime.view.cameraState() });
      sourceReturnInteracted = false;
      pendingSourceUi = undefined;
      return {
        navTab: activeTab,
        focus,
        id,
        scroll: {
          navigation: elements.navPaneBody.scrollTop,
          inspector: elements.inspectorBody.scrollTop,
          map: elements.mapHost.scrollTop
        },
        searchCount: state.searchResults.items.length
      };
    }
  };
  render();
  return app;

  /** The SVG graph view, created on first use and kept for the app's lifetime. */
  function graphView(): GraphView | undefined {
    if (graphRuntime.view) {
      return graphRuntime.view;
    }

    if (!options.workerUrl) {
      graphRuntime.error = 'The layout worker is not available in this build.';
      return undefined;
    }

    graphRuntime.view = createGraphView({
      workerUrl: options.workerUrl,
      onSelect: (selection) => {
        const entityId = selection.nodeIds[0];
        const relationId = selection.edgeIds[0];
        if (relationId) {
          // The edge id is the representative relation, so evidence can be paged.
          dispatch({ type: 'relationSelected', relationId });
        } else if (entityId) {
          dispatch({ type: 'entitySelected', entityId });
        }
      },
      onActivate: (selection) => {
        const entityId = selection.nodeIds[0];
        if (entityId) {
          drillDown(entityId);
        }
      },
      onError: (message) => {
        graphRuntime.error = message;
        render();
      },
      onCameraChanged: (camera) => dispatch({ type: 'cameraChanged', camera })
    });
    elements.graphHost.append(graphRuntime.view.element);
    // A camera from the persisted state is applied to the first projection instead of
    // fitting, so a restored view keeps the zoom and position.
    if (state.camera) {
      graphRuntime.view.applyCamera(state.camera);
    }

    return graphRuntime.view;
  }
}

function renderTopBar(elements: ShellElements, state: ViewState): void {
  const tr = translator(state.language);
  elements.setLanguage(state.language);
  elements.languageToggle.textContent = state.language === 'en' ? '日本語' : 'English';
  elements.languageToggle.setAttribute(
    'aria-label',
    tr(state.language === 'en' ? 'Switch to Japanese' : 'Switch to English')
  );
  elements.zoom.value = String(Math.round((state.camera?.zoom ?? 1) * 100));
  elements.nodeSpacing.value = String(state.layout.nodeSpacing);
  elements.rankSpacing.value = String(state.layout.rankSpacing);
  elements.layoutDirection.value = state.layout.direction;
  for (const input of [elements.zoom, elements.nodeSpacing, elements.rankSpacing]) {
    const output = input.parentElement?.querySelector('output');
    if (output) output.value = `${input.value}${input === elements.zoom ? '%' : 'px'}`;
  }
  for (const key of ['profile', 'omissions', 'legend'] as const)
    elements.imageOptions[key].checked = state.imageOptions[key];
  elements.legend.replaceChildren();
  const kinds = [
    ...new Set(
      selectVisibleData(state)
        .nodes.map(
          (node) => node.projectKind ?? (node.granularity === 'project' ? node.kind : undefined)
        )
        .filter((kind): kind is string => !!kind)
    )
  ].sort();
  for (const kind of kinds) {
    const item = document.createElement('span');
    item.textContent = tr(kind);
    item.style.borderLeft = `4px solid ${projectKindColor(kind)}`;
    elements.legend.append(item);
  }
  const meaning = document.createElement('span');
  meaning.textContent = state.queryMetadata
    ? tr(
        'Candidates and unresolved relations are leaves; they do not prove further resolved paths.'
      )
    : tr('Dashed: inferred · Red / ⟳: cycle · G: generated · ext: external');
  elements.legend.append(meaning);
  elements.targetName.textContent = state.target?.name ?? tr('No target');
  elements.targetPath.textContent = state.target?.relativePath ?? '';
  elements.targetPath.hidden =
    !state.target?.relativePath || state.target.relativePath === state.target.name;
  elements.modeSelect.value = state.mode;
  elements.modeSelect.hidden = elements.profileButton.hidden = !!state.queryMetadata;
  elements.modeSelect.disabled = state.status === 'analyzing';
  elements.configuration.value = state.profile.configuration ?? 'Debug';
  elements.platform.value = state.profile.platform ?? '';
  elements.configuration.disabled = elements.platform.disabled = state.status === 'analyzing';
  elements.backButton.disabled = state.history.length === 0;
  elements.dirtyBanner.hidden = !state.scope.dirtyRemapped;
  elements.dirtyBanner.textContent = state.scope.dirtyRemapped
    ? tr('dirty-remapped · Unsaved cursor mapped to the saved index')
    : '';
  const extended = state.scope.kind === 'impact' || state.scope.kind === 'shortestPath';
  if (extended && elements.depthSelect.options.length === 3) {
    for (let depth = 4; depth <= 8; depth++)
      elements.depthSelect.add(new Option('', String(depth)));
  }
  for (const option of elements.depthSelect.options) {
    const depth = Number(option.value);
    if (depth <= 3) continue;
    option.hidden = option.disabled = !extended;
    option.textContent = tr('Depth {0}', depth);
  }
  elements.depthSelect.value = String(
    extended ? (state.scope.depth ?? 8) : Math.min(state.scope.depth ?? 1, 3)
  );
  elements.depthSelect.disabled =
    !extended && state.scope.kind !== 'dependencies' && state.scope.kind !== 'dependents';
  const typeOption =
    elements.granularitySelect.querySelector<HTMLOptionElement>('option[value="type"]');
  if (typeOption) {
    typeOption.disabled = !state.capabilities.typeGraph;
    typeOption.title = state.capabilities.typeGraph ? '' : tr('Type analysis requires Semantic');
    typeOption.textContent = tr(state.queryMetadata ? 'Symbols' : 'Type');
  }
  const savedExportPending =
    !!state.queryMetadata && (!state.projection || !state.projectionRequestId);
  elements.exportButton.disabled = elements.copyButton.disabled = savedExportPending;
  elements.exportButton.title = elements.copyButton.title = savedExportPending
    ? tr('This operation is unavailable for saved index.')
    : '';
  const controls = elements.filterControls;
  const saved = !!state.queryMetadata;
  controls.resultKinds.parentElement!.hidden = !saved;
  controls.resultKinds.disabled = state.queryMetadata?.resultFilterVersion !== 1;
  controls.resultKinds.title = controls.resultKinds.disabled
    ? tr('Filtering is unavailable in this saved reader.')
    : '';
  controls.resultKinds.value =
    state.filters.resultKinds?.length === 1 ? state.filters.resultKinds[0] : 'all';
  for (const control of [controls.tests, controls.generated]) control.parentElement!.hidden = saved;
  for (const control of [controls.basis, controls.kinds, controls.projectKinds, controls.relations])
    control.hidden = saved;
  controls.external.disabled = saved && state.queryMetadata?.resultFilterVersion !== 1;
  controls.tests.checked = state.filters.includeTests !== false;
  controls.external.checked = state.filters.includeExternal !== false;
  controls.generated.checked = state.filters.includeGenerated !== false;
  for (const [input, selected] of [
    [controls.basis, state.filters.basis],
    [controls.kinds, state.filters.kinds],
    [controls.projectKinds, state.filters.projectKinds],
    [controls.relations, state.filters.relationKinds]
  ] as const)
    for (const option of input.querySelectorAll<HTMLInputElement>('input'))
      option.checked = selected?.includes(option.value as never) === true;

  const primary = selectPrimaryAction(state);
  elements.analyzeButton.disabled = primary.disabled;
  elements.analyzeButton.textContent = tr(primary.label);
  elements.analyzeButton.setAttribute('aria-label', tr(primary.label));
  elements.analyzeButton.title =
    state.queryMetadata && primary.disabled && primary.intent !== 'cancel'
      ? tr('Updating requires workspace trust and no other active saved update.')
      : '';
  elements.modeSelect.disabled ||= !!state.queryMetadata;
  elements.configuration.disabled ||= !!state.queryMetadata;
  elements.platform.disabled ||= !!state.queryMetadata;

  elements.breadcrumbs.replaceChildren(
    ...selectBreadcrumbs(state).map((crumb) => {
      const span = document.createElement('span');
      span.className = 'sd-crumb';
      span.textContent = crumb;
      return span;
    })
  );

  const statusMessage = selectStatusMessage(state);
  if (elements.statusText.textContent !== statusMessage)
    elements.statusText.textContent = statusMessage;
  elements.statusText.dataset.status = state.status;
}

function renderError(elements: ShellElements, state: ViewState): void {
  if (!state.error) {
    elements.errorBar.hidden = true;
    elements.errorBar.textContent = '';
    return;
  }

  elements.errorBar.hidden = false;
  elements.errorBar.textContent = `${state.error.code}: ${state.error.message}`;
}

interface StructureContext {
  requestTree: (
    parentId: string,
    granularity: 'project' | 'namespace' | 'type',
    cursor?: string
  ) => void;
  expanded: Set<string>;
  rerender: () => void;
  dispatch: (action: ViewAction) => void;
}

function renderNavigation(
  elements: ShellElements,
  state: ViewState,
  activeTab: NavTab,
  context: StructureContext
): void {
  elements.navPaneBody.setAttribute('aria-labelledby', `sd-tab-${activeTab}`);
  const focused =
    document.activeElement instanceof HTMLElement &&
    elements.navPaneBody.contains(document.activeElement)
      ? document.activeElement
      : undefined;
  const focusedId = focused?.dataset.entityId;
  const focusClass = focused?.classList.contains('sd-tree-toggle')
    ? 'sd-tree-toggle'
    : 'sd-node-item';
  for (const tabButton of Array.from(
    elements.navTabs.querySelectorAll<HTMLButtonElement>('button')
  )) {
    const isActive = tabButton.dataset.tab === activeTab;
    tabButton.classList.toggle('active', isActive);
    tabButton.setAttribute('aria-selected', isActive ? 'true' : 'false');
    tabButton.tabIndex = isActive ? 0 : -1;
  }

  elements.navPaneBody.replaceChildren();
  if (activeTab === 'structure') {
    renderStructureTab(elements, state, context);
  } else if (activeTab === 'cycles') {
    renderCyclesTab(elements, state, context.dispatch);
  } else {
    renderAnalysisTab(elements, state, context.dispatch);
  }
  if (focusedId)
    [...elements.navPaneBody.querySelectorAll<HTMLButtonElement>(`.${focusClass}`)]
      .find((button) => button.dataset.entityId === focusedId)
      ?.focus();
}

function renderStructureTab(
  elements: ShellElements,
  state: ViewState,
  context: StructureContext
): void {
  const tr = translator(state.language);
  renderSearchResults(elements, state);

  const visible = selectVisibleData(state);
  const lens = ['impact', 'shortestPath', 'cycle'].includes(state.scope.kind);
  if (state.queryMetadata && state.savedUpdate?.canUpdate && !lens) {
    const changes = document.createElement('button');
    changes.type = 'button';
    changes.className = 'sd-button sd-button-small';
    changes.textContent = tr('Impact of changes since HEAD');
    changes.addEventListener('click', () =>
      context.dispatch({
        type: 'scopeChanged',
        scope: { kind: 'impact', gitDiff: 'HEAD', depth: 8 },
        granularity: 'type'
      })
    );
    elements.navPaneBody.append(changes);
  }
  const entityById = new Map(
    Object.values(state.tree)
      .flatMap((page) => page.items)
      .map((entity) => [entity.id, entity])
  );
  const branch = (
    entity: import('../../src/view/protocolV2').EntitySummary
  ): NavigationTreeNode => ({
    id: entity.id,
    label: state.queryMetadata && !lens ? savedEntityLabel(entity) : entity.name,
    granularity: entity.granularity,
    kind: entity.kind,
    inCycle: entity.inCycle,
    category: entity.category,
    hops: entity.hops,
    isExternal: entity.isExternal,
    canExpand: !lens && entity.granularity !== 'type',
    moreCursor: state.tree[entity.id]?.nextCursor,
    children: lens ? [] : (state.tree[entity.id]?.items ?? []).map(branch)
  });
  const tree =
    state.tree.root && !lens
      ? state.tree.root.items.map(branch)
      : state.queryMetadata
        ? visible.nodes.map(branch)
        : buildNavigationTree(visible.nodes);
  const container = document.createElement('div');
  elements.navPaneBody.append(container);
  renderNavigationTree(container, {
    language: state.language,
    nodes: tree,
    selectedId: state.selection.entityId,
    expanded: context.expanded,
    onSelect: (entityId) =>
      elements.navPaneBody.dispatchEvent(
        new CustomEvent('sd-select', { detail: { entityId }, bubbles: true })
      ),
    onToggle: (entityId) => {
      if (context.expanded.has(entityId)) {
        context.expanded.delete(entityId);
      } else {
        context.expanded.add(entityId);
        const entity = entityById.get(entityId);
        if (entity && !state.tree[entityId])
          context.requestTree(entityId, entity.granularity === 'project' ? 'namespace' : 'type');
      }

      context.rerender();
    },
    onLoadMore: (entityId, cursor) =>
      context.requestTree(
        entityId,
        entityById.get(entityId)?.granularity === 'project' ? 'namespace' : 'type',
        cursor
      )
  });
  if (!lens && state.tree.root?.nextCursor) {
    const more = document.createElement('button');
    more.type = 'button';
    more.className = 'sd-button';
    more.textContent = tr(state.queryMetadata ? 'Load more symbols' : 'Load more projects');
    more.addEventListener('click', () =>
      context.requestTree('root', 'project', state.tree.root.nextCursor)
    );
    container.append(more);
  }
}

/** Search hits from the whole index, including entities the view does not show. */
function renderSearchResults(elements: ShellElements, state: ViewState): void {
  const tr = translator(state.language);
  if (
    state.search.trim().length === 0 &&
    !(state.queryMetadata && ['project', 'namespace'].includes(state.scope.kind))
  ) {
    return;
  }

  const results = selectSearchPresentation(state);
  const block = document.createElement('section');
  block.className = 'sd-search-results';
  const heading = document.createElement('h3');
  const metadata = state.searchResults.queryMetadata;
  heading.textContent = metadata
    ? tr('Search results ({0} returned)', metadata.returnedCount)
    : results.length === 0 && !state.searchResults.pending
      ? tr('No match for "{0}"', state.search)
      : tr('Search results ({0} of {1})', results.length, state.searchResults.total);
  block.append(heading);
  if (metadata) renderQueryMetadata(block, metadata, state.language);

  if (state.searchResults.pending && results.length === 0) {
    block.append(message(tr('Searching the analyzed index...'), 'sd-note'));
  }

  const list = document.createElement('ul');
  for (const result of results.slice(0, metadata ? 500 : 20)) {
    const item = document.createElement('li');
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'sd-node-item';
    if (metadata) renderSavedEntityLabel(button, result.entity, tr);
    else button.textContent = result.entity.name;
    button.addEventListener('click', () =>
      elements.navPaneBody.dispatchEvent(
        new CustomEvent('sd-select', { detail: { entityId: result.entity.id }, bubbles: true })
      )
    );
    item.append(button);

    if (result.visibility !== 'visible') {
      item.append(
        badge(result.visibility === 'outsideBudget' ? tr('outside view') : tr('outside filters'))
      );
      const show = document.createElement('button');
      show.type = 'button';
      show.className = 'sd-button sd-button-small';
      show.textContent = tr('Show');
      show.addEventListener('click', () =>
        elements.navPaneBody.dispatchEvent(
          new CustomEvent('sd-show-temporary', {
            detail: { entityId: result.entity.id },
            bubbles: true
          })
        )
      );
      item.append(show);
    }

    list.append(item);
  }

  block.append(list);
  if (metadata && state.searchResults.nextCursor) {
    const more = document.createElement('button');
    more.className = 'sd-button';
    more.type = 'button';
    more.textContent = tr('More results');
    more.disabled = state.searchResults.pending;
    more.addEventListener('click', () =>
      elements.navPaneBody.dispatchEvent(new CustomEvent('sd-search-more'))
    );
    block.append(more);
  }

  if (state.temporaryDisplayIds.length > 0) {
    const reset = document.createElement('button');
    reset.type = 'button';
    reset.className = 'sd-button sd-button-small';
    reset.textContent = tr('Hide {0} row(s) outside filters', state.temporaryDisplayIds.length);
    reset.addEventListener('click', () =>
      elements.navPaneBody.dispatchEvent(new CustomEvent('sd-hide-temporary', { bubbles: true }))
    );
    block.append(reset);
  }

  elements.navPaneBody.append(block);
}

function renderCyclesTab(
  elements: ShellElements,
  state: ViewState,
  dispatch: (action: ViewAction) => void
): void {
  if (state.queryMetadata && !state.capabilities.cycleWitness) {
    elements.navPaneBody.append(
      message(
        translator(state.language)('Cycle analysis is unavailable for saved index.'),
        'sd-note'
      )
    );
    return;
  }
  const tr = translator(state.language);
  const cycles = state.cycles;
  if (cycles.length === 0) {
    elements.navPaneBody.append(
      message(
        tr(
          state.queryMetadata
            ? state.granularity === 'type'
              ? 'Choose Projects or Namespaces to inspect cycles.'
              : 'No cycles in this view.'
            : 'No dependency cycles in this analysis.'
        ),
        'sd-empty'
      )
    );
    return;
  }

  if (!state.queryMetadata)
    elements.navPaneBody.append(
      message(
        tr(
          '{0} cycle group(s). A group is a set of mutually reachable types; only the witness is a real path.',
          cycles.length
        ),
        'sd-note'
      )
    );

  const nameOf = (id: string): string =>
    state.projection?.nodes.find((node) => node.id === id)?.name ?? id;

  const list = document.createElement('ul');
  list.className = 'sd-cycle-list';
  for (const group of cycles) {
    const item = document.createElement('li');
    item.className = 'sd-cycle-item';
    item.dataset.cycleId = group.id;

    const header = document.createElement('div');
    header.className = 'sd-cycle-header';
    const label = document.createElement('strong');
    label.textContent = tr(
      '{0} member(s) · {1} edge(s)',
      group.memberIds.length,
      group.internalRelationIds.length
    );
    header.append(label);
    header.append(badge(group.witness ? tr('Verified cycle') : tr('Cycle unverified')));
    item.append(header);

    const focus = document.createElement('button');
    focus.type = 'button';
    focus.className = 'sd-button sd-button-small';
    focus.textContent = tr('Show this cycle');
    focus.addEventListener('click', () =>
      dispatch({
        type: 'scopeChanged',
        granularity:
          group.scope === 'project' || group.scope === 'namespace' ? group.scope : 'type',
        scope: { kind: 'cycle', id: group.id, depth: null }
      })
    );
    item.append(focus);

    // The member list is a sorted set and is labelled as such: it is never a route.
    const members = document.createElement('ul');
    members.className = 'sd-cycle-members';
    for (const memberId of [...group.memberIds].sort()) {
      const memberItem = document.createElement('li');
      const memberButton = document.createElement('button');
      memberButton.type = 'button';
      memberButton.className = 'sd-node-item';
      memberButton.textContent = nameOf(memberId);
      memberButton.title = memberId;
      memberButton.addEventListener('click', () =>
        dispatch({ type: 'entitySelected', entityId: memberId })
      );
      memberItem.append(memberButton);
      members.append(memberItem);
    }

    item.append(members, message(tr('Members are a set sorted by name, not a path.'), 'sd-note'));

    if (group.witness && group.witness.relationIds.length > 0) {
      const pathHeading = document.createElement('h4');
      pathHeading.textContent = tr('Verified cycle ({0} edges)', group.witness.relationIds.length);
      item.append(pathHeading);
      const path = document.createElement('ol');
      path.className = 'sd-cycle-path';
      group.witness.relationIds.forEach((relationId, index) => {
        const pathItem = document.createElement('li');
        const edge = document.createElement('button');
        edge.type = 'button';
        edge.className = 'sd-node-item';
        edge.textContent = `${nameOf(group.witness!.memberIds[index])} → ${nameOf(
          group.witness!.memberIds[index + 1] ?? group.witness!.memberIds[0]
        )}`;
        edge.title = tr('{0} (show evidence for this edge)', relationId);
        edge.addEventListener('click', () => dispatch({ type: 'relationSelected', relationId }));
        pathItem.append(edge);
        path.append(pathItem);
      });
      item.append(path);
    } else {
      item.append(
        message(tr('No actual cycle has been verified; only mutual reachability.'), 'sd-note')
      );
    }

    list.append(item);
  }

  elements.navPaneBody.append(list);
}

function renderAnalysisTab(
  elements: ShellElements,
  state: ViewState,
  dispatch: (action: ViewAction) => void
): void {
  const tr = translator(state.language);
  if (state.queryMetadata) {
    renderQueryMetadata(elements.navPaneBody, state.queryMetadata, state.language);
    elements.navPaneBody.append(
      message(
        tr('Symbols keep their original kind. Type/member aggregation is not connected.'),
        'sd-note'
      )
    );
    return;
  }
  const rows: Array<[string, string]> = [
    ['Status', tr(state.status)],
    [
      'Mode',
      tr(state.mode === 'quick' ? 'Quick (declared/inferred)' : 'Semantic (resolved references)')
    ],
    ['Analysis id', state.analysisId ?? '—']
  ];

  if (state.coverage) {
    rows.push([
      'Coverage',
      tr(
        'discovered {0} · loaded {1} · analyzed {2} · failed {3} · skipped {4}',
        state.coverage.discovered,
        state.coverage.loaded,
        state.coverage.analyzed,
        state.coverage.failed,
        state.coverage.skipped
      )
    ]);
  }

  if (state.progress) {
    rows.push([
      'Progress',
      `${tr(state.progress.stage)} · ${Math.round(state.progress.elapsedMs)} ms`
    ]);
  }

  const list = document.createElement('dl');
  list.className = 'sd-facts';
  for (const [label, value] of rows) {
    const term = document.createElement('dt');
    term.textContent = tr(label);
    const definition = document.createElement('dd');
    definition.textContent = value;
    list.append(term, definition);
  }

  elements.navPaneBody.append(list);
  if (state.variantOptions.length) {
    elements.navPaneBody.append(
      message(
        tr(
          'Target frameworks: Automatic keeps evaluated reference variants separate. A change requires Analyze.'
        ),
        'sd-note'
      )
    );
    const projects = new Map<string, ViewState['variantOptions']>();
    for (const variant of state.variantOptions)
      projects.set(variant.projectLogicalId, [
        ...(projects.get(variant.projectLogicalId) ?? []),
        variant
      ]);
    for (const [projectLogicalId, variants] of projects) {
      const label = document.createElement('label');
      label.textContent = variants[0].projectPath;
      const picker = document.createElement('select');
      picker.setAttribute('aria-label', tr('Target framework: {0}', variants[0].projectPath));
      for (const tfm of ['', ...new Set(variants.map((variant) => variant.targetFramework))]) {
        const option = document.createElement('option');
        option.value = tfm;
        option.textContent = tfm || tr('Automatic');
        picker.append(option);
      }
      picker.value =
        state.profile.projectVariants?.find(
          (variant) => variant.projectLogicalId === projectLogicalId
        )?.targetFramework ?? '';
      picker.addEventListener('change', () =>
        dispatch({
          type: 'profileChanged',
          profile: {
            ...state.profile,
            projectVariants: [
              ...(state.profile.projectVariants ?? []).filter(
                (variant) => variant.projectLogicalId !== projectLogicalId
              ),
              ...(picker.value ? [{ projectLogicalId, targetFramework: picker.value }] : [])
            ]
          }
        })
      );
      label.append(picker);
      elements.navPaneBody.append(label);
    }
  }

  if (state.limitations.length > 0) {
    const heading = document.createElement('h3');
    heading.textContent = tr('Limitations');
    elements.navPaneBody.append(heading);
    const limitations = document.createElement('ul');
    limitations.className = 'sd-limitations';
    for (const limitation of state.limitations) {
      const item = document.createElement('li');
      item.textContent = limitation.message;
      item.dataset.code = limitation.code;
      limitations.append(item);
    }

    elements.navPaneBody.append(limitations);
  }
}

function renderCenter(
  elements: ShellElements,
  state: ViewState,
  graphView: () => GraphView | undefined,
  graphError: () => string | undefined
): void {
  const tr = translator(state.language);
  elements.granularitySelect.value = state.granularity;
  for (const kindButton of Array.from(
    elements.viewKindButtons.querySelectorAll<HTMLButtonElement>('button')
  )) {
    const isActive = kindButton.dataset.viewKind === state.viewKind;
    kindButton.classList.toggle('active', isActive);
    kindButton.setAttribute('aria-pressed', isActive ? 'true' : 'false');
  }

  if (elements.searchInput.value !== state.search) {
    elements.searchInput.value = state.search;
  }

  const visible = selectVisibleData(state);
  const graphStamp = JSON.stringify([
    state.analysisId,
    state.viewKind,
    state.scope,
    state.search,
    !!state.queryMetadata,
    state.queryMetadata && [
      state.queryMetadata.workspaceId,
      state.queryMetadata.snapshotId,
      state.queryMetadata.generation,
      [...state.queryMetadata.variantIds].sort()
    ],
    visible.nodes.map((node) => node.id),
    visible.edges.map((edge) => edge.id)
  ]);
  const focusedTableRow =
    state.queryMetadata &&
    state.viewKind === 'table' &&
    !elements.mapContent.hidden &&
    elements.graphHost.dataset.queryRender === graphStamp &&
    document.activeElement instanceof HTMLElement &&
    elements.mapContent.contains(document.activeElement) &&
    document.activeElement.matches('tr[data-entity-id]')
      ? document.activeElement.dataset.entityId
      : undefined;
  elements.graphHost.dataset.queryRender = graphStamp;
  elements.mapContent.replaceChildren();
  elements.mapHost.dataset.viewKind = state.viewKind;
  elements.graphControls.hidden = state.viewKind !== 'graph';

  if (!state.projection) {
    elements.mapSummary.textContent = '';
    elements.graphHost.hidden = true;
    elements.mapContent.hidden = false;
    elements.mapContent.append(emptyStateMessage(state));
    return;
  }

  const summaryParts = state.queryMetadata
    ? [
        queryResultSummary(
          (state.viewKind === 'table' && ['project', 'namespace'].includes(state.scope.kind)
            ? state.searchResults.queryMetadata
            : state.projection.queryMetadata) ?? state.queryMetadata,
          state.language
        ),
        tr(
          '{0} node(s), {1} relation(s) shown from the returned graph',
          visible.nodes.length,
          visible.edges.length
        )
      ]
    : [
        tr('{0} node(s) shown of {1}', visible.nodes.length, visible.totalNodeCount),
        tr('{0} relation(s) of {1}', visible.edges.length, visible.totalEdgeCount)
      ];
  if (visible.filterCount > 0) {
    summaryParts.push(tr('{0} filter(s)', visible.filterCount));
  }

  if (visible.isFilteredEmpty) {
    summaryParts.push(tr('no match for the current search or filters'));
  }

  elements.mapSummary.textContent = summaryParts.join(' · ');

  if (state.scope.kind === 'shortestPath' && !state.projection.nodes.length) {
    elements.graphHost.hidden = true;
    elements.mapContent.hidden = false;
    elements.mapContent.append(
      message(tr('No path found within depth {0}.', state.scope.depth ?? 8), 'sd-empty')
    );
    return;
  }

  if (visible.isFilteredEmpty) {
    elements.graphHost.hidden = true;
    elements.mapContent.hidden = false;
    const empty = message(tr('No match for the current search or filters.'), 'sd-empty');
    const reset = document.createElement('button');
    reset.type = 'button';
    reset.className = 'sd-button';
    reset.textContent = tr('Clear search and filters');
    reset.addEventListener('click', () => {
      elements.searchInput.value = '';
      elements.mapHost.dispatchEvent(new CustomEvent('sd-reset-filters', { bubbles: true }));
    });
    empty.append(reset);
    elements.mapContent.append(empty);
    return;
  }

  const tableOptions = {
    language: state.language,
    rows: selectTableRows(state).rows,
    sort: state.tableSort,
    page: selectTableRows(state).page,
    pageCount: selectTableRows(state).pageCount,
    totalItems: selectTableRows(state).totalItems,
    selectedId: state.selection.entityId,
    onSort: (key: SortState['key']) =>
      elements.mapHost.dispatchEvent(
        new CustomEvent('sd-sort', { detail: { key }, bubbles: true })
      ),
    onPage: (page: number) =>
      elements.mapHost.dispatchEvent(
        new CustomEvent('sd-page', { detail: { page }, bubbles: true })
      ),
    onSelect: (entityId: string) =>
      elements.mapHost.dispatchEvent(
        new CustomEvent('sd-select', { detail: { entityId }, bubbles: true })
      ),
    onActivate: (entityId: string) =>
      elements.mapHost.dispatchEvent(
        new CustomEvent('sd-activate', { detail: { entityId }, bubbles: true })
      )
  };

  let graphShown = false;
  if (state.viewKind === 'graph') {
    const view = graphView();
    if (view && !graphError()) {
      view.setLanguage(state.language);
      view.setLayout(state.layout);
      graphShown = true;
      elements.graphHost.hidden = false;
      elements.mapContent.hidden = true;
      // The graph shows exactly what the search and filters select, so the summary and
      // the picture can never disagree; the host's totals stay in the summary.
      const renderedProjection = {
        ...state.projection,
        nodes: visible.nodes,
        edges: visible.edges
      };
      void view
        .update(
          state.queryMetadata
            ? {
                ...renderedProjection,
                nodes: visible.nodes.map((node) => ({ ...node, name: savedEntityLabel(node) }))
              }
            : renderedProjection,
          scopeLabel(state)
        )
        .then(() => {
          if (elements.graphHost.dataset.queryRender === graphStamp)
            decorateSavedGraph(
              elements.graphHost,
              state.queryMetadata ? renderedProjection : undefined,
              state.language
            );
        });
      // Selection and inspector state never change the layout; only the highlight.
      view.setSelection(
        state.selection.entityId ? [state.selection.entityId] : [],
        state.selection.relationId ? [state.selection.relationId] : []
      );
    } else {
      const reason = graphError() ?? 'the layout worker is unavailable';
      elements.mapContent.append(
        message(
          tr(
            'The interactive graph is unavailable ({0}). The table below shows the same analysis.',
            reason
          ),
          'sd-note'
        )
      );
    }
  }

  elements.graphHost.hidden = !graphShown;
  elements.mapContent.hidden = graphShown;

  // The table is rendered even while the graph is shown, so switching views never
  // depends on the graph having succeeded.
  if (state.queryMetadata)
    renderSavedQueryTable(
      elements.mapContent,
      state,
      tableOptions.onSelect,
      tableOptions.onActivate,
      tableOptions.onPage
    );
  else renderEntityTable(elements.mapContent, tableOptions);
  if (focusedTableRow && !graphShown)
    [...elements.mapContent.querySelectorAll<HTMLElement>('tr[data-entity-id]')]
      .find((row) => row.dataset.entityId === focusedTableRow)
      ?.focus({ preventScroll: true });
  if (state.viewKind === 'graph' && !graphShown) {
    elements.mapContent.prepend(
      message(
        tr(
          'The interactive graph is unavailable ({0}). The table below shows the same analysis.',
          graphError() ?? tr('the layout worker is unavailable')
        ),
        'sd-note'
      )
    );
  }
}

function savedEntityLabel(entity: EntitySummary): string {
  return `[${entity.kind ?? 'unknown'} · ${entity.certainty ?? 'unknown'}] ${entity.name}`;
}

function renderSavedEntityLabel(button: HTMLElement, entity: EntitySummary, tr: Translator): void {
  button.textContent = savedEntityLabel(entity);
  const location = document.createElement('span');
  location.className = 'sd-node-meta';
  location.textContent = `${entity.resultKind ?? tr('unclassified')} · ${entity.path ?? tr('Location unavailable')}`;
  const reason = document.createElement('span');
  reason.className = 'sd-node-meta';
  reason.textContent = `${tr('Reason')}: ${entity.reason ?? tr('Not returned')}`;
  button.append(location, reason);
}

function renderQueryMetadata(
  container: HTMLElement,
  metadata: QueryResultMetadata,
  language: ViewState['language']
): void {
  const tr = translator(language);
  container.append(message(queryResultSummary(metadata, language), 'sd-note'));
  const facts = document.createElement('dl');
  facts.className = 'sd-facts';
  for (const [label, value] of [
    ['Workspace id', metadata.workspaceId],
    ['Snapshot id', metadata.snapshotId],
    ['Generation', String(metadata.generation)],
    ['Variants', metadata.variantIds.join(', ') || '—']
  ]) {
    const term = document.createElement('dt');
    term.textContent = tr(label);
    const definition = document.createElement('dd');
    definition.textContent = value;
    facts.append(term, definition);
  }
  container.append(facts);
  for (const issue of metadata.diagnostics) {
    const note = message(`${issue.code}: ${issue.message}`, 'sd-note');
    note.dataset.code = issue.code;
    container.append(note);
  }
}

/** Saved Query does not supply the legacy occurrence/cycle counters. */
function renderSavedQueryTable(
  container: HTMLElement,
  state: ViewState,
  onSelect: (id: string) => void,
  onActivate: (id: string) => void,
  onPage: (page: number) => void
): void {
  const tr = translator(state.language);
  const page = selectTableRows(state);
  container.replaceChildren();
  container.dataset.role = 'entity-table';
  const table = document.createElement('table');
  table.className = 'sd-table';
  table.setAttribute('aria-label', tr('Returned symbols'));
  const head = document.createElement('thead');
  const header = document.createElement('tr');
  for (const label of ['Name', 'Kind', 'Certainty']) {
    const cell = document.createElement('th');
    cell.scope = 'col';
    if (label === 'Name' || label === 'Kind') {
      const key = label === 'Name' ? 'name' : 'kind';
      if (state.tableSort.key === key)
        cell.setAttribute(
          'aria-sort',
          state.tableSort.direction === 'asc' ? 'ascending' : 'descending'
        );
      const sort = document.createElement('button');
      sort.type = 'button';
      sort.textContent = tr(label);
      sort.addEventListener('click', () =>
        container.dispatchEvent(
          new CustomEvent('sd-sort', {
            bubbles: true,
            detail: { key }
          })
        )
      );
      cell.append(sort);
    } else cell.textContent = tr(label);
    header.append(cell);
  }
  head.append(header);
  const body = document.createElement('tbody');
  for (const { entity, temporary } of page.rows) {
    const row = document.createElement('tr');
    row.dataset.entityId = entity.id;
    row.tabIndex = 0;
    row.setAttribute('aria-selected', String(entity.id === state.selection.entityId));
    row.classList.toggle('sd-row-selected', entity.id === state.selection.entityId);
    row.addEventListener('click', () => onSelect(entity.id));
    row.addEventListener('dblclick', () => onActivate(entity.id));
    row.addEventListener('keydown', (event) => {
      if (event.key === 'Enter') {
        event.preventDefault();
        onActivate(entity.id);
      } else if (event.key === ' ' && !event.ctrlKey && !event.metaKey && !event.altKey) {
        event.preventDefault();
        onSelect(entity.id);
      }
    });
    for (const value of [
      entity.name,
      entity.kind ?? tr('unknown'),
      entity.certainty ?? tr('unknown')
    ]) {
      const cell = document.createElement('td');
      cell.textContent = value;
      row.append(cell);
    }
    if (temporary) row.firstElementChild?.append(badge(tr('outside filters')));
    body.append(row);
  }
  table.append(head, body);
  const footer = document.createElement('div');
  footer.className = 'sd-table-footer';
  footer.append(
    message(
      tr(
        '{0} row(s) · page {1}/{2} · 100 per page',
        page.totalItems,
        page.page + 1,
        page.pageCount
      ),
      'sd-note'
    )
  );
  if (page.pageCount > 1) {
    for (const [label, destination] of [
      ['Previous', page.page - 1],
      ['Next', page.page + 1]
    ] as const) {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'sd-button';
      button.textContent = tr(label);
      button.disabled = destination < 0 || destination >= page.pageCount;
      button.addEventListener('click', () => onPage(destination));
      footer.append(button);
    }
  }
  container.append(table, footer);
}

function renderSavedQueryInspector(
  elements: ShellElements,
  state: ViewState,
  dispatch: (action: ViewAction) => void,
  options: ViewerAppOptions
): void {
  const tr = translator(state.language);
  const body = elements.inspectorBody;
  body.replaceChildren();
  const savedEvidence =
    state.evidence?.relationId === state.selection.relationId ? state.evidence : undefined;
  const relation =
    savedEvidence?.relation ??
    [
      ...(state.details?.relations?.outgoing ?? []),
      ...(state.details?.relations?.incoming ?? [])
    ].find((item) => item.id === state.selection.relationId);
  // Relation details are transient provider data, not additions to the graph/export.
  const edge = relation
    ? { ...relation, kinds: [relation.kind] }
    : state.projection?.edges.find((item) => item.id === state.selection.relationId);
  const details = state.details?.entityId === state.selection.entityId ? state.details : undefined;
  const associated =
    state.projection?.nodes.find((item) => item.id === state.selection.entityId) ??
    state.searchResults.items.find((item) => item.id === state.selection.entityId);
  const selected = details?.entity ?? associated;
  // Resolving the symbol itself does not resolve the tentative relation that reached it.
  const entity =
    selected && (associated?.certainty === 'Candidate' || associated?.certainty === 'Unresolved')
      ? { ...selected, certainty: associated.certainty }
      : selected;
  const metadata = edge
    ? (savedEvidence?.queryMetadata ??
      (relation ? state.details?.queryMetadata : state.projection?.queryMetadata))
    : details?.queryMetadata;
  if (state.selection.relationId) {
    const nameOf = (id: string): string =>
      (relation?.sourceId === id
        ? relation.sourceName
        : relation?.targetId === id
          ? relation.targetName
          : undefined) ??
      state.projection?.nodes.find((node) => node.id === id)?.name ??
      id;
    elements.inspectorTitle.textContent = edge
      ? `${nameOf(edge.sourceId)} → ${nameOf(edge.targetId)}`
      : state.selection.relationId;
    if (edge) {
      for (const [label, value] of [
        ['Kind', edge.kinds.join(', ')],
        ['Certainty', edge.certainty ?? tr('unknown')],
        ['Variant', edge.variantId ?? tr('unknown')],
        ['Source occurrence', edge.sourceOccurrenceId ?? tr('unknown')],
        ['Target occurrence', edge.targetOccurrenceId ?? tr('unknown')]
      ])
        body.append(message(`${tr(label)}: ${value}`, 'sd-note'));
      if (savedEvidence) {
        const heading = document.createElement('h3');
        heading.textContent = tr('Saved evidence location');
        body.append(heading);
        for (const item of savedEvidence.items) {
          if (typeof item.id === 'string' && item.location) {
            const open = document.createElement('button');
            open.type = 'button';
            open.className = 'sd-button';
            open.textContent = tr('Open in editor');
            open.dataset.sourceReturn = 'evidence';
            open.dataset.sourceId = item.id as string;
            open.addEventListener('click', () => options.onOpenEvidence?.(item.id as string));
            body.append(open);
          }
          const location =
            item.location && typeof item.location === 'object' && !Array.isArray(item.location)
              ? (item.location as Record<string, unknown>)
              : undefined;
          const rawSpan =
            location?.rawSpan &&
            typeof location.rawSpan === 'object' &&
            !Array.isArray(location.rawSpan)
              ? (location.rawSpan as Record<string, unknown>)
              : undefined;
          for (const [label, value] of [
            ['Source id', location?.sourceId],
            ['Content hash', location?.contentHash]
          ] as const)
            if (typeof value === 'string')
              body.append(message(`${tr(label)}: ${value}`, 'sd-note'));
          if (
            rawSpan &&
            ['start', 'length', 'end'].every(
              (key) =>
                typeof rawSpan[key] === 'number' &&
                Number.isSafeInteger(rawSpan[key]) &&
                (rawSpan[key] as number) >= 0
            )
          )
            body.append(
              message(
                `${tr('Raw UTF-16 span')}: [${rawSpan.start}, ${rawSpan.end}) · length ${rawSpan.length}`,
                'sd-note'
              )
            );
        }
        if (!savedEvidence.items.length)
          body.append(message(tr('No saved evidence location returned.'), 'sd-note'));
      }
    }
  } else if (state.selection.entityId) {
    elements.inspectorTitle.textContent = entity?.name ?? state.selection.entityId;
    body.append(
      message(
        `${tr('Kind')}: ${entity?.kind ?? tr('unknown')} · ${tr('Certainty')}: ${entity?.certainty ?? tr('unknown')}`,
        'sd-note'
      )
    );
    if (!details) body.append(message(tr('Loading details...'), 'sd-note'));
    if (entity) {
      body.append(
        message(`${tr('Location')}: ${entity.path ?? tr('Location unavailable')}`, 'sd-note')
      );
      body.append(message(`${tr('Reason')}: ${entity.reason ?? tr('Not returned')}`, 'sd-note'));
    }
    if (entity && ['Type', 'Member', 'Document', 'Section'].includes(entity.kind ?? '')) {
      const open = document.createElement('button');
      open.type = 'button';
      open.className = 'sd-button';
      open.textContent = tr(
        entity.kind === 'Document' || entity.kind === 'Section'
          ? 'Open document'
          : 'Open declaration'
      );
      open.disabled = entity.sourceLocationAvailable === false;
      if (open.disabled) {
        open.title = tr('Source location unavailable');
        body.append(message(tr('Source location unavailable'), 'sd-note'));
      }
      open.addEventListener('click', () => options.onOpenDeclaration?.(entity.id));
      open.dataset.sourceReturn = 'declaration';
      open.dataset.sourceId = entity.id;
      body.append(open);
    }
    const canTrace = (item: EntitySummary) =>
      item.certainty === 'Resolved' &&
      ['Type', 'Member', 'Document', 'Section', 'Route'].includes(item.kind ?? '');
    if (entity && canTrace(entity)) {
      const actions = document.createElement('div');
      actions.className = 'sd-inspector-actions';
      const impact = document.createElement('button');
      impact.className = 'sd-button';
      impact.type = 'button';
      impact.textContent = tr('Show impact');
      impact.addEventListener('click', () =>
        dispatch({
          type: 'revealRequested',
          entityId: entity.id,
          scope: { kind: 'impact', id: entity.id, depth: 8 },
          granularity: 'type'
        })
      );
      actions.append(impact);
      const path = document.createElement('select');
      path.setAttribute('aria-label', tr('Shortest path to…'));
      path.add(new Option(tr('Shortest path to…'), ''));
      const targets = new Map(
        [
          ...(state.projection?.nodes ?? []),
          ...state.searchResults.items,
          ...(details?.dependencies ?? []),
          ...(details?.dependents ?? [])
        ]
          .filter((item) => item.id !== entity.id && canTrace(item))
          .map((item) => [item.id, item])
      );
      for (const target of targets.values())
        path.add(new Option(target.fullName || target.name, target.id));
      path.disabled = targets.size === 0;
      path.addEventListener('change', () => {
        if (path.value)
          dispatch({
            type: 'revealRequested',
            entityId: entity.id,
            scope: { kind: 'shortestPath', id: entity.id, targetId: path.value, depth: 8 },
            granularity: 'type'
          });
      });
      actions.append(path);
      body.append(actions);
    }
    for (const [kind, label, entries] of [
      ['dependencies', 'Dependencies (returned entries)', details?.dependencies ?? []],
      ['dependents', 'Dependents (returned entries)', details?.dependents ?? []]
    ] as const) {
      const heading = document.createElement('h3');
      heading.textContent = tr(label);
      body.append(heading);
      for (const entry of entries) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'sd-node-item';
        renderSavedEntityLabel(button, entry, tr);
        button.disabled = entry.certainty !== 'Resolved';
        if (button.disabled)
          button.title = tr(
            'Candidates and unresolved relations are leaves; they do not prove further resolved paths.'
          );
        button.addEventListener('click', () =>
          dispatch({ type: 'entitySelected', entityId: entry.id })
        );
        body.append(button);
      }
      const relations =
        (kind === 'dependencies' ? details?.relations?.outgoing : details?.relations?.incoming) ??
        [];
      if (!entries.length && !relations.length)
        body.append(message(tr('No related entries returned.'), 'sd-note'));
      for (const relation of relations) {
        const inspect = document.createElement('button');
        inspect.type = 'button';
        inspect.className = 'sd-node-item';
        inspect.dataset.relationId = relation.id;
        inspect.textContent = tr(
          'Inspect relation: {0} → {1} · {2} · {3}',
          relation.sourceName ?? relation.sourceId,
          relation.targetName ?? relation.targetId,
          tr(relation.kind),
          tr(relation.certainty)
        );
        inspect.addEventListener('click', () =>
          dispatch({ type: 'relationSelected', relationId: relation.id })
        );
        body.append(inspect);
      }
      const explore = document.createElement('button');
      explore.type = 'button';
      explore.className = 'sd-button';
      explore.textContent = tr(
        kind === 'dependencies' ? 'Explore dependencies' : 'Explore dependents'
      );
      explore.disabled = entity?.certainty !== 'Resolved';
      explore.addEventListener('click', () =>
        dispatch({
          type: 'revealRequested',
          entityId: state.selection.entityId!,
          scope: { kind, id: state.selection.entityId, depth: 1 },
          granularity: 'type'
        })
      );
      body.append(explore);
    }
  } else {
    elements.inspectorTitle.textContent = tr('Details');
    body.append(message(tr('Select a node or relation to inspect it.'), 'sd-empty'));
  }
  if (
    details?.candidateOrigins?.length &&
    !state.selection.relationId &&
    state.status !== 'stale'
  ) {
    const section = document.createElement('section');
    section.dataset.candidateInvestigation = '';
    section.append(
      message(
        tr('The relationship is unconfirmed; check declaration existence separately.'),
        'sd-note'
      )
    );
    for (const origin of details.candidateOrigins) {
      const investigate = document.createElement('button');
      investigate.type = 'button';
      investigate.className = 'sd-button';
      investigate.textContent = tr('Investigate declaration: {0}', origin.targetName);
      investigate.dataset.candidateOrigin = origin.originId;
      investigate.dataset.sourceReturn = 'declaration';
      investigate.dataset.sourceId = details.entityId;
      investigate.disabled = state.candidateInvestigation?.pending === true;
      investigate.addEventListener('click', () => {
        dispatch({ type: 'candidateInvestigationRequested', originId: origin.originId });
        options.onInvestigateCandidate?.(origin.originId);
      });
      section.append(investigate);
    }
    const investigation = state.candidateInvestigation;
    if (investigation) {
      const dismiss = document.createElement('button');
      dismiss.type = 'button';
      dismiss.className = 'sd-button';
      dismiss.textContent = tr('Close declaration investigation');
      dismiss.dataset.candidateDismiss = '';
      dismiss.addEventListener('click', () =>
        dispatch({ type: 'candidateInvestigationDismissed' })
      );
      section.append(dismiss);
      if (investigation.pending) section.append(message(tr('Loading declarations…'), 'sd-note'));
      const response = investigation.response;
      if (response) {
        renderQueryMetadata(section, response.queryMetadata, state.language);
        if (response.reason)
          section.append(
            message(
              response.reason === 'catalog-incomplete'
                ? tr('The symbol catalog is incomplete.')
                : response.reason,
              'sd-note'
            )
          );
        if (response.unavailableReason)
          section.append(message(tr(response.unavailableReason), 'sd-note'));
        if (response.queryMetadata.truncated)
          section.append(message(tr('Returned declaration list is truncated.'), 'sd-note'));
        if (!response.declarations.length)
          section.append(message(tr('Source location unavailable'), 'sd-note'));
        response.declarations.forEach((declaration, index) => {
          const open = document.createElement('button');
          open.type = 'button';
          open.className = 'sd-button';
          open.textContent = tr('Open declaration {0}: {1}', index + 1, declaration.path);
          open.dataset.candidateDeclaration = declaration.capabilityId;
          open.addEventListener('click', () =>
            options.onOpenCandidateDeclaration?.(response.originId, declaration.capabilityId)
          );
          section.append(open);
        });
      }
    }
    body.append(section);
  }
  renderQueryMetadata(body, metadata ?? state.queryMetadata!, state.language);
  body.append(
    message(
      tr(
        'Candidates and unresolved relations are leaves; they do not prove further resolved paths.'
      ),
      'sd-note'
    )
  );
  body.append(
    message(
      tr(
        'Legacy evidence aggregation/paging, context copy and exports are unavailable for saved index.'
      ),
      'sd-note'
    )
  );
}

function decorateSavedGraph(
  host: HTMLElement,
  projection: Projection | undefined,
  language: ViewState['language']
): void {
  const tr = translator(language);
  const edges = new Map(projection?.edges.map((edge) => [edge.id, edge]));
  for (const group of host.querySelectorAll<SVGGElement>('g.edge')) {
    group.querySelector('.sd-query-certainty')?.remove();
    group.querySelector('.sd-query-title')?.remove();
    const edge = edges.get(group.getAttribute('data-id') ?? '');
    if (!edge) continue;
    const certainty = edge.certainty ?? tr('unknown');
    const label = `${edge.kinds.join(', ')} · ${tr('Certainty')}: ${certainty}`;
    group.setAttribute('aria-label', label);
    const title = document.createElementNS('http://www.w3.org/2000/svg', 'title');
    title.setAttribute('class', 'sd-query-title');
    title.textContent = label;
    group.append(title);
    const path = group.querySelector<SVGPathElement>('path.edge-line');
    if (
      path &&
      typeof path.getTotalLength === 'function' &&
      typeof path.getPointAtLength === 'function'
    ) {
      const position = path.getPointAtLength(path.getTotalLength() / 2);
      const text = document.createElementNS('http://www.w3.org/2000/svg', 'text');
      text.setAttribute('class', 'sd-query-certainty');
      text.setAttribute('x', String(position.x));
      text.setAttribute('y', String(position.y - 4));
      text.setAttribute('fill', 'var(--vscode-foreground)');
      text.setAttribute('font-size', '10');
      text.setAttribute('text-anchor', 'middle');
      text.setAttribute('pointer-events', 'none');
      text.textContent = certainty;
      group.append(text);
    }
  }
}

/** Human-readable scope label for the graph header/exports. */
export function imageMetadata(state: ViewState): string[] {
  const tr = translator(state.language);
  if (state.queryMetadata)
    return [
      queryResultSummary(state.queryMetadata, state.language),
      tr('This operation is unavailable for saved index.')
    ];
  const notes: string[] = [];
  const visible = selectVisibleData(state);
  if (state.imageOptions.profile) {
    const profile = state.resultProfile ?? state.profile;
    notes.push(
      `SharpDeps: ${state.target?.relativePath ?? tr('Unknown target')} · ${tr((state.resultMode ?? state.mode) === 'quick' ? 'Quick' : 'Semantic')} · ${tr(state.status)}`
    );
    notes.push(
      tr('Profile: {0} / {1}', profile.configuration ?? 'Debug', profile.platform ?? tr('Default'))
    );
    for (const variant of state.variantOptions)
      notes.push(`TFM: ${variant.projectPath} — ${variant.targetFramework}`);
  }
  if (state.imageOptions.omissions) {
    notes.push(
      tr(
        'Scope: {0} · Search: {1}',
        scopeLabel(state, state.language),
        state.search || tr('(none)')
      )
    );
    notes.push(
      tr(
        'Shown {0}/{1} nodes; {2}/{3} relations; truncated: {4}',
        visible.nodes.length,
        visible.totalNodeCount,
        visible.edges.length,
        visible.totalEdgeCount,
        tr(state.projectionTruncated ? 'yes' : 'no')
      )
    );
    notes.push(tr('Filters: {0}', JSON.stringify(state.filters)));
    for (const limitation of state.limitations)
      notes.push(tr('Limitation: {0}', limitation.message));
  }
  if (state.imageOptions.legend) {
    notes.push(
      tr(
        'Legend: dashed = inferred; solid = declared/evaluated/resolved (see relation kind); red / ⟳ = cycle; G = generated; ext = external'
      )
    );
    notes.push(
      tr(
        'Project kinds: {0}',
        [
          ...new Set(
            visible.nodes
              .map((node) => node.projectKind ?? node.kind)
              .filter((kind): kind is string => !!kind)
          )
        ]
          .sort()
          .map((kind) => tr(kind))
          .join(', ') || tr('(none)')
      )
    );
  }
  return notes;
}

function scopeLabel(state: ViewState, language: ViewState['language'] = 'en'): string {
  const tr = translator(language);
  const scope = state.scope;
  if (!scope || scope.kind === 'root') {
    return state.queryMetadata ? tr('Returned symbols') : tr('all {0}', tr(state.granularity));
  }

  const origin = state.projection?.nodes.find((node) => node.id === scope.id);
  const name = origin?.name ?? scope.gitDiff ?? scope.id ?? '';
  if (scope.kind === 'shortestPath') {
    const target = state.projection?.nodes.find((node) => node.id === scope.targetId);
    return name + ' → ' + (target?.name ?? scope.targetId ?? '');
  }
  const depth =
    scope.kind === 'dependencies' || scope.kind === 'dependents'
      ? tr(' (depth {0})', scope.depth ?? 1)
      : '';
  return `${tr(scope.kind)}: ${name}${depth}`;
}

function emptyStateMessage(state: ViewState): HTMLElement {
  const tr = translator(state.language);
  switch (state.status) {
    case 'noTarget':
      return message(tr('Select a solution or project and choose Analyze.'), 'sd-empty');
    case 'ready':
      return message(
        tr('Ready to analyze. The previous result is not shown until a new one arrives.'),
        'sd-empty'
      );
    case 'analyzing':
      return message(selectStatusMessage(state), 'sd-empty');
    case 'failed':
      return message(
        tr('The analysis failed: {0}', state.error?.message ?? tr('unknown reason')),
        'sd-empty sd-empty-error'
      );
    case 'cancelled':
      return message(tr('The analysis was stopped.'), 'sd-empty');
    case 'stale':
      return message(
        tr('This result is out of date. Analyze again to refresh.'),
        'sd-empty sd-empty-stale'
      );
    default:
      return message(tr('No projection for this scope.'), 'sd-empty');
  }
}

function message(text: string, className: string): HTMLElement {
  const node = document.createElement('p');
  node.className = className;
  node.textContent = text;
  return node;
}

function badge(text: string): HTMLElement {
  const node = document.createElement('span');
  node.className = 'sd-badge';
  node.textContent = text;
  return node;
}
