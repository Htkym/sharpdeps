import type { Granularity } from '../../src/view/protocolV2';
//
// Only small, path-free fields are persisted: the target name, selection, filters,
// scope, panes, table page, and the graph camera. Nothing here can start an analysis,
// and an unknown schema version or a malformed value is ignored instead of trusted.
// Pane widths are clamped so a state saved on a wide screen cannot break a narrow one.

import type { Filters, Scope } from '../../src/view/protocolV2';
import type { ViewState, ViewKind } from './state';
import type { SortKey, SortState } from './query';

export const VIEW_STATE_VERSION = 1;

export interface PersistedViewState {
  version: number;
  mode?: ViewState['mode'];
  language?: ViewState['language'];
  profile?: ViewState['profile'];
  layout?: ViewState['layout'];
  imageOptions?: ViewState['imageOptions'];
  history?: ViewState['history'];
  temporaryDisplayIds?: string[];
  targetName?: string;
  targetRelativePath?: string;
  selection?: { entityId?: string; relationId?: string };
  filters?: Record<string, unknown>;
  granularity?: Granularity;
  viewKind?: ViewKind;
  scope?: Scope;
  search?: string;
  paneWidths?: { navigation: number; inspector: number };
  tablePage?: number;
  tableSort?: SortState;
  camera?: { zoom: number; scrollLeft: number; scrollTop: number };
}

export interface RestoredViewState {
  state: Partial<ViewState>;
  /** True when the persisted state was written by a different schema version. */
  versionMismatch: boolean;
}

const MIN_NAV_WIDTH = 140;
const MAX_NAV_WIDTH = 480;
const MIN_INSPECTOR_WIDTH = 200;
const MAX_INSPECTOR_WIDTH = 720;
const MIN_ZOOM = 0.2;
const MAX_ZOOM = 6;
const MAX_SEARCH_LENGTH = 200;

export function serializeViewState(
  state: ViewState,
  camera?: { zoom: number; scrollLeft: number; scrollTop: number }
): PersistedViewState {
  return {
    version: VIEW_STATE_VERSION,
    mode: state.mode,
    language: state.language,
    profile: state.profile,
    layout: state.layout,
    imageOptions: state.imageOptions,
    history: state.history.slice(-20),
    temporaryDisplayIds: state.temporaryDisplayIds,
    targetName: state.target?.name,
    targetRelativePath: state.target?.relativePath,
    selection: { ...state.selection },
    filters: { ...state.filters } as Record<string, unknown>,
    granularity: state.granularity,
    viewKind: state.viewKind,
    scope: state.scope,
    search: state.search,
    paneWidths: { ...state.paneWidths },
    tablePage: state.tablePage,
    tableSort: state.tableSort,
    camera
  };
}

export function deserializeViewState(raw: unknown): RestoredViewState {
  if (typeof raw !== 'object' || raw === null) {
    return { state: {}, versionMismatch: false };
  }

  const value = raw as Record<string, unknown>;
  if (value.version !== VIEW_STATE_VERSION) {
    // An older or newer schema is not guessed at; the view simply starts fresh.
    return { state: {}, versionMismatch: typeof value.version === 'number' };
  }

  const state: Partial<ViewState> = {};
  if (value.language === 'en' || value.language === 'ja') state.language = value.language;
  const layout = recordOf(value.layout);
  if (layout && typeof layout.nodeSpacing === 'number' && typeof layout.rankSpacing === 'number')
    state.layout = {
      direction: layout.direction === 'DOWN' ? 'DOWN' : 'RIGHT',
      nodeSpacing: Math.max(10, Math.min(160, layout.nodeSpacing)),
      rankSpacing: Math.max(20, Math.min(240, layout.rankSpacing))
    };
  const imageOptions = recordOf(value.imageOptions);
  if (imageOptions)
    state.imageOptions = {
      profile: imageOptions.profile !== false,
      omissions: imageOptions.omissions !== false,
      legend: imageOptions.legend !== false
    };
  if (value.mode === 'quick' || value.mode === 'semantic') state.mode = value.mode;
  const profile = recordOf(value.profile);
  if (profile)
    state.profile = {
      configuration: stringOf(profile.configuration, 64) ?? 'Debug',
      platform: stringOf(profile.platform, 64),
      projectVariants: Array.isArray(profile.projectVariants)
        ? profile.projectVariants
            .filter((item): item is { projectLogicalId: string; targetFramework: string } => {
              const record = recordOf(item);
              return (
                !!record &&
                typeof record.projectLogicalId === 'string' &&
                /^prj_[0-9a-f]{16}$/.test(record.projectLogicalId) &&
                typeof record.targetFramework === 'string' &&
                record.targetFramework.length <= 100
              );
            })
            .slice(0, 1000)
        : undefined
    };
  state.temporaryDisplayIds =
    stringArray(value.temporaryDisplayIds, 300)?.filter((id) =>
      /^(prj|ns|ty)_[0-9a-f]{16}$/.test(id)
    ) ?? [];
  if (Array.isArray(value.history))
    state.history = value.history.slice(-20).flatMap((item) => {
      const record = recordOf(item);
      const scope = sanitizeScope(record?.scope);
      if (
        !record ||
        !scope ||
        !['project', 'namespace', 'type'].includes(String(record.granularity))
      )
        return [];
      return [
        {
          scope,
          granularity: record.granularity as Granularity,
          selectionId: stringOf(record.selectionId, 64),
          relationId: stringOf(record.relationId, 64),
          camera: deserializeCamera(record.camera) ?? null,
          search: searchOf(record.search),
          filters: sanitizeFilters(recordOf(record.filters) ?? {}),
          viewKind:
            record.viewKind === 'graph' || record.viewKind === 'table'
              ? record.viewKind
              : undefined,
          tablePage: deserializeTablePage(record.tablePage),
          tableSort: deserializeTableSort(record.tableSort),
          searchCount:
            typeof record.searchCount === 'number' &&
            Number.isSafeInteger(record.searchCount) &&
            record.searchCount >= 0 &&
            record.searchCount <= 500
              ? record.searchCount
              : undefined
        }
      ];
    });

  const targetName = stringOf(value.targetName, 200);
  const targetRelativePath = stringOf(value.targetRelativePath, 500);
  if (targetName && targetRelativePath) {
    state.target = { name: targetName, relativePath: targetRelativePath };
  }

  const selection = recordOf(value.selection);
  if (selection) {
    const entityId = stringOf(selection.entityId, 64);
    const relationId = stringOf(selection.relationId, 64);
    if (entityId || relationId) {
      state.selection = { entityId, relationId };
    }
  }

  const filters = recordOf(value.filters);
  if (filters) {
    state.filters = sanitizeFilters(filters);
  }

  const granularity = value.granularity;
  if (granularity === 'project' || granularity === 'namespace' || granularity === 'type') {
    state.granularity = granularity;
  }

  const viewKind = value.viewKind;
  if (viewKind === 'graph' || viewKind === 'table') {
    state.viewKind = viewKind;
  }

  const scope = sanitizeScope(value.scope);
  if (scope) {
    state.scope = scope;
  }

  const search = searchOf(value.search);
  if (search !== undefined) {
    state.search = search;
  }

  const paneWidths = recordOf(value.paneWidths);
  if (paneWidths) {
    state.paneWidths = {
      navigation: clampNumber(paneWidths.navigation, MIN_NAV_WIDTH, MAX_NAV_WIDTH, 220),
      inspector: clampNumber(paneWidths.inspector, MIN_INSPECTOR_WIDTH, MAX_INSPECTOR_WIDTH, 320)
    };
  }

  const tablePage = deserializeTablePage(value.tablePage);
  if (tablePage !== undefined) state.tablePage = tablePage;
  const tableSort = deserializeTableSort(value.tableSort);
  if (tableSort) state.tableSort = tableSort;

  return { state, versionMismatch: false };
}

export function restoreViewState(raw: unknown): RestoredViewState {
  const restored = deserializeViewState(raw);
  const camera = deserializeCamera((raw as { camera?: unknown } | null)?.camera);
  if (camera) {
    restored.state.camera = camera;
  }

  return restored;
}

/** The camera part is restored separately: it belongs to the graph view, not the shell. */
export function deserializeCamera(
  raw: unknown
): { zoom: number; scrollLeft: number; scrollTop: number } | undefined {
  const value = recordOf(raw);
  if (!value) {
    return undefined;
  }

  const zoom = numberOf(value.zoom);
  const scrollLeft = numberOf(value.scrollLeft);
  const scrollTop = numberOf(value.scrollTop);
  if (zoom === undefined || scrollLeft === undefined || scrollTop === undefined) {
    return undefined;
  }

  return {
    // Zoom keeps its fraction: only pane widths are rounded to whole pixels.
    zoom: Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, zoom)),
    scrollLeft: Math.max(0, scrollLeft),
    scrollTop: Math.max(0, scrollTop)
  };
}

function deserializeTablePage(raw: unknown): number | undefined {
  const page = numberOf(raw);
  return page !== undefined && page >= 0 ? Math.floor(page) : undefined;
}

function deserializeTableSort(raw: unknown): SortState | undefined {
  const sort = recordOf(raw);
  if (
    !sort ||
    typeof sort.key !== 'string' ||
    !['name', 'kind', 'project', 'dependencies', 'dependents', 'cycle'].includes(
      String(sort.key)
    ) ||
    (sort.direction !== 'asc' && sort.direction !== 'desc')
  )
    return undefined;
  return { key: sort.key as SortKey, direction: sort.direction };
}

function sanitizeFilters(filters: Record<string, unknown>): Filters {
  const sanitized: Filters = {};
  const resultKinds = stringArray(filters.resultKinds, 2)?.filter(
    (kind): kind is 'code' | 'docs' => kind === 'code' || kind === 'docs'
  );
  if (resultKinds?.length) sanitized.resultKinds = [...new Set(resultKinds)];
  const kinds = stringArray(filters.kinds, 50);
  if (kinds) {
    sanitized.kinds = kinds;
  }

  const projectKinds = stringArray(filters.projectKinds, 20);
  if (projectKinds) {
    sanitized.projectKinds = projectKinds;
  }

  const basis = stringArray(filters.basis, 10);
  if (basis) {
    sanitized.basis = basis;
  }
  const relations = stringArray(filters.relationKinds, 20);
  if (relations) sanitized.relationKinds = relations as Filters['relationKinds'];

  for (const key of ['includeGenerated', 'includeExternal', 'includeTests'] as const) {
    if (typeof filters[key] === 'boolean') {
      sanitized[key] = filters[key];
    }
  }

  return sanitized;
}

function sanitizeScope(value: unknown): Scope | undefined {
  const scope = recordOf(value);
  if (!scope) {
    return undefined;
  }

  const allowed: Scope['kind'][] = [
    'root',
    'project',
    'namespace',
    'type',
    'dependencies',
    'dependents',
    'cycle',
    'impact',
    'shortestPath'
  ];
  const kind = allowed.find((entry) => entry === scope.kind);
  if (!kind) {
    return undefined;
  }

  const id = stringOf(scope.id, 64) ?? null;
  const depth = numberOf(scope.depth);
  const targetId = stringOf(scope.targetId, 64);
  const gitDiff = stringOf(scope.gitDiff, 256);

  // A local scope without an id would be meaningless (and would silently show the whole
  // graph), so it degrades to root instead.
  if (
    (kind !== 'root' && !id && !(kind === 'impact' && gitDiff)) ||
    (kind === 'shortestPath' && !targetId)
  ) {
    return { kind: 'root', id: null, depth: null };
  }

  return {
    kind,
    id,
    depth: depth === undefined ? null : depth,
    ...(kind === 'shortestPath' ? { targetId } : {}),
    ...(kind === 'impact' && gitDiff ? { gitDiff } : {}),
    ...(scope.dirtyRemapped === true ? { dirtyRemapped: true } : {})
  };
}

function stringArray(value: unknown, limit: number): string[] | undefined {
  if (!Array.isArray(value)) {
    return undefined;
  }

  return value.filter((entry): entry is string => typeof entry === 'string').slice(0, limit);
}

function clampNumber(value: unknown, min: number, max: number, fallback: number): number {
  const numeric = numberOf(value);
  if (numeric === undefined) {
    return fallback;
  }

  return Math.min(max, Math.max(min, Math.round(numeric)));
}

function searchOf(value: unknown): string | undefined {
  return typeof value === 'string' && value.length <= MAX_SEARCH_LENGTH ? value : undefined;
}

function stringOf(value: unknown, maxLength: number): string | undefined {
  return typeof value === 'string' && value.length > 0 && value.length <= maxLength
    ? value
    : undefined;
}

function numberOf(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function recordOf(value: unknown): Record<string, unknown> | undefined {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : undefined;
}
