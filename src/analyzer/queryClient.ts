import { execFile } from 'node:child_process';
import * as path from 'node:path';

export type QueryCertainty = 'Resolved' | 'Candidate' | 'Unresolved';
export interface QueryLocation {
  sourceId: string;
  sourceVersion?: string;
  contentHash?: string;
  rawSpan?: { start: number; length: number; end: number };
}
export interface QueryOccurrence {
  id: string;
  logicalSymbolId: string;
  variantId: string;
  location?: QueryLocation;
  declarations?: QueryLocation[];
}
export interface QueryNode {
  id: string;
  kind: string;
  name: string;
  parentId?: string;
  signature?: string;
  location?: QueryLocation;
}
export interface QueryEdge {
  id: string;
  sourceNodeId: string;
  targetNodeId: string;
  sourceOccurrenceId?: string;
  targetOccurrenceId?: string;
  variantId?: string;
  kind: string;
  certainty: QueryCertainty;
  producer: string;
  evidence?: QueryLocation;
}
export interface QueryItem {
  id: string;
  kind: string;
  label: string;
  certainty: QueryCertainty;
  path?: string;
  reason?: string;
  resultKind?: 'Code' | 'Docs' | 'Other';
  node?: QueryNode;
  edge?: QueryEdge;
  displaySource?: string;
  displayTarget?: string;
  occurrence?: QueryOccurrence;
  evidence?: QueryLocation;
}
export interface QuerySnapshot {
  workspaceId: string;
  id: string;
  generation: number;
  variantIds: string[];
  variantCount: number;
  coverage: 'CompleteWithinScope' | 'Partial' | 'Failed';
  freshness: string;
  resultFilterVersion?: number;
  symbolDeclarationRowsVersion?: number;
  namespaceBrowseVersion?: number;
}
export interface QueryWireReply {
  apiVersion: '1';
  requestId: string;
  snapshot: QuerySnapshot;
  items: QueryItem[];
  candidates: QueryItem[];
  unresolved: QueryItem[];
  truncated: boolean;
  truncationReasons: string[];
  nextCursor?: string;
  diagnostics: { code: string; message: string }[];
  errors: { code: string; message: string }[];
}
export interface SavedQueryClient {
  readonly ready: Promise<QueryWireReply>;
  request(request: Selection): Promise<QueryWireReply>;
  fileAt?(path: string): FileEntry | undefined;
  typeAt?(relativePath: string, offset: number, variants: string[]): QueryItem | undefined;
  dispose(): void;
}

export class QueryClientError extends Error {
  constructor(public readonly code: string) {
    super(`Saved Query failed (${code}).`);
  }
}

export interface Selection extends Record<string, unknown> {
  kind: 'Status' | 'Browse' | 'Search' | 'Impact' | 'Symbol';
  requestId: string;
  scope: {
    variantIds: string[];
    kind?: string;
    projectId?: string;
    parentId?: string;
    resultKinds?: string[];
    includeExternal?: boolean;
  };
  freshness?: 'AllowStale';
  pageSize?: number;
  term?: string;
  cursor?: string;
  ids?: string[];
  nodeId?: string;
  dependents?: boolean;
  includeDeclarationRows?: boolean;
  budget?: { maxNodes: number; maxEdges: number; maxDepth: number };
}

type Variant = { id: string; projectId: string; targetFramework: string; configuration: string };
type FileEntry = { sourceId: string; relativePath?: string; contentHash: string };

function requireValue(condition: unknown): asserts condition {
  if (!condition) throw new QueryClientError('QUERY_PROTOCOL_INVALID');
}

function rows(value: unknown): Record<string, unknown>[] {
  requireValue(Array.isArray(value) && value.length <= 1_000_000 && value.every(isRecord));
  return value;
}

function at<T>(items: T[], ordinal: unknown): T {
  requireValue(
    typeof ordinal === 'number' &&
      Number.isSafeInteger(ordinal) &&
      ordinal >= 0 &&
      ordinal < items.length
  );
  return items[ordinal];
}

function group<T>(groups: Map<string, T[]>, key: string, value: T) {
  const list = groups.get(key);
  if (list) list.push(value);
  else groups.set(key, [value]);
}

export class QueryClient implements SavedQueryClient {
  readonly ready: Promise<QueryWireReply>;
  private readonly stop = new AbortController();
  private readonly nodes = new Map<string, QueryNode>();
  private readonly bySource = new Map<string, FileEntry>();
  private readonly occurrences = new Map<string, QueryOccurrence[]>();
  private readonly incoming = new Map<string, QueryEdge[]>();
  private readonly outgoing = new Map<string, QueryEdge[]>();
  private readonly edges: QueryEdge[] = [];
  private readonly children = new Map<string, string[]>();
  private readonly variants = new Map<string, Variant>();

  constructor(options: {
    dotnetPath: string;
    cliPath: string;
    root: string;
    cwd: string;
    timeoutSeconds: number;
  }) {
    if (
      ![options.dotnetPath, options.cliPath, options.root, options.cwd].every(
        (v) => path.isAbsolute(v) && !v.includes('\0')
      ) ||
      path.extname(options.cliPath).toLowerCase() !== '.dll' ||
      !Number.isInteger(options.timeoutSeconds) ||
      options.timeoutSeconds < 1 ||
      options.timeoutSeconds > 3600
    )
      throw new QueryClientError('QUERY_ARGUMENT_INVALID');
    this.ready = new Promise((resolve, reject) => {
      execFile(
        options.dotnetPath,
        [options.cliPath, 'relations', '--map', '--json', '--root', options.root],
        {
          cwd: options.cwd,
          windowsHide: true,
          encoding: 'buffer',
          timeout: options.timeoutSeconds * 1000,
          maxBuffer: 256 * 1024 * 1024,
          signal: this.stop.signal
        },
        (error, stdout) => {
          try {
            if (this.stop.signal.aborted) throw new QueryClientError('QUERY_SESSION_CLOSED');
            if (error && !stdout.length) throw new QueryClientError('QUERY_CLI_UNAVAILABLE');
            const data: unknown = JSON.parse(
              new TextDecoder('utf-8', { fatal: true }).decode(stdout)
            );
            if (error)
              throw new QueryClientError(
                isRecord(data) && Array.isArray(data.errors) && data.errors.length
                  ? readIssue(data.errors[0])
                  : 'QUERY_CLI_UNAVAILABLE'
              );
            resolve(this.load(data));
          } catch (error) {
            reject(
              error instanceof QueryClientError
                ? error
                : new QueryClientError('QUERY_PROTOCOL_INVALID')
            );
          }
        }
      );
    });
  }

  private load(data: unknown): QueryWireReply {
    requireValue(
      isRecord(data) &&
        isText(data.workspaceId) &&
        isText(data.snapshotId) &&
        typeof data.generation === 'number' &&
        Number.isSafeInteger(data.generation) &&
        data.generation > 0 &&
        ['CompleteWithinScope', 'Partial', 'Failed'].includes(String(data.coverage))
    );
    const files = rows(data.files).map((file) => {
      requireValue(
        isText(file.sourceId) &&
          (file.relativePath === undefined ||
            (isText(file.relativePath) &&
              !/[\\:]/.test(file.relativePath) &&
              file.relativePath.split('/').every((p) => p && p !== '.' && p !== '..'))) &&
          isText(file.contentHash) &&
          /^[0-9a-f]{64}$/.test(file.contentHash) &&
          !this.bySource.has(file.sourceId)
      );
      this.bySource.set(file.sourceId, file as FileEntry);
      return file as FileEntry;
    });
    const resolveLocation = (value: unknown): QueryLocation | undefined => {
      if (value === undefined) return undefined;
      requireValue(isRecord(value));
      const { start, length } = value;
      const { sourceId, contentHash } = at(files, value.file);
      requireValue(
        typeof start === 'number' &&
          typeof length === 'number' &&
          start >= 0 &&
          length >= 0 &&
          Number.isSafeInteger(start) &&
          Number.isSafeInteger(length) &&
          start + length <= 64 * 1024 * 1024
      );
      return { sourceId, contentHash, rawSpan: { start, length, end: start + length } };
    };
    const nodes = rows(data.nodes).map((n) => {
      requireValue(
        isText(n.id) &&
          isText(n.kind) &&
          typeof n.name === 'string' &&
          n.name.length <= 65536 &&
          optionalText(n.parentId) &&
          optionalText(n.signature) &&
          !this.nodes.has(n.id)
      );
      const node: QueryNode = {
        id: n.id,
        kind: n.kind,
        name: n.name,
        parentId: n.parentId,
        signature: n.signature,
        location: resolveLocation(n.location)
      };
      this.nodes.set(node.id, node);
      if (node.kind === 'Member' && node.parentId) group(this.children, node.parentId, node.id);
      return node;
    });
    const variants = rows(data.variants).map((v) => {
      requireValue(
        isText(v.id) &&
          /^hvar_[0-9a-f]{64}$/.test(v.id) &&
          isText(v.projectId) &&
          this.nodes.get(v.projectId)?.kind === 'Project' &&
          isText(v.targetFramework) &&
          isText(v.configuration) &&
          !this.variants.has(v.id)
      );
      this.variants.set(v.id, v as Variant);
      return v as Variant;
    });
    const occurrences = rows(data.occurrences).map((o) => {
      requireValue(isText(o.id) && /^hocc_[0-9a-f]{64}$/.test(o.id));
      const logicalSymbolId = at(nodes, o.symbol).id;
      const variantId = at(variants, o.variant).id;
      const declarations = rows(o.declarations).map((location) => resolveLocation(location)!);
      const occurrence: QueryOccurrence = {
        id: o.id,
        logicalSymbolId,
        variantId,
        location: declarations[0],
        declarations
      };
      group(this.occurrences, logicalSymbolId, occurrence);
      return occurrence;
    });
    const ids = new Set<string>();
    for (const e of rows(data.edges)) {
      requireValue(
        isText(e.id) &&
          !ids.has(e.id) &&
          isText(e.kind) &&
          isText(e.producer) &&
          ['Resolved', 'Candidate', 'Unresolved'].includes(String(e.certainty))
      );
      ids.add(e.id);
      const source = at(nodes, e.source);
      const target = at(nodes, e.target);
      const from =
        e.sourceOccurrence === undefined ? undefined : at(occurrences, e.sourceOccurrence);
      const to = e.targetOccurrence === undefined ? undefined : at(occurrences, e.targetOccurrence);
      const variantId = e.variant === undefined ? undefined : at(variants, e.variant).id;
      requireValue(
        (!from || (from.logicalSymbolId === source.id && variantId === from.variantId)) &&
          (!to || to.logicalSymbolId === target.id)
      );
      const edge: QueryEdge = {
        id: e.id,
        sourceNodeId: source.id,
        targetNodeId: target.id,
        sourceOccurrenceId: from?.id,
        targetOccurrenceId: to?.id,
        variantId,
        kind: e.kind,
        certainty: e.certainty as QueryCertainty,
        producer: e.producer,
        evidence: resolveLocation(e.evidence)
      };
      this.edges.push(edge);
      group(this.incoming, target.id, edge);
      group(this.outgoing, source.id, edge);
    }
    const snapshot: QuerySnapshot = {
      workspaceId: data.workspaceId,
      id: data.snapshotId,
      generation: data.generation,
      variantCount: variants.length,
      variantIds: [...this.variants.keys()],
      coverage: data.coverage as QuerySnapshot['coverage'],
      freshness: 'unverified',
      resultFilterVersion: 1,
      symbolDeclarationRowsVersion: 1,
      namespaceBrowseVersion: 1
    };
    return this.empty(snapshot, 'ready');
  }

  private empty(snapshot: QuerySnapshot, requestId: string): QueryWireReply {
    return {
      apiVersion: '1',
      snapshot,
      requestId,
      items: [],
      candidates: [],
      unresolved: [],
      diagnostics: [],
      errors: [],
      truncated: false,
      truncationReasons: []
    };
  }

  private ancestor(id: string, kind: string): string | undefined {
    let node = this.nodes.get(id);
    for (let i = 0; node && i < 128; i++) {
      if (node.kind === kind) return node.id;
      node = node.parentId ? this.nodes.get(node.parentId) : undefined;
    }
    if (node) throw new QueryClientError('QUERY_PARENT_CYCLE');
    return undefined;
  }

  private nodeItem(
    node: QueryNode,
    variants: Set<string>,
    certainty: QueryCertainty = 'Resolved'
  ): QueryItem {
    const matching = this.occurrences.get(node.id)?.find((o) => variants.has(o.variantId));
    const location = matching?.location ?? node.location;
    const path = location ? this.bySource.get(location.sourceId)?.relativePath : undefined;
    const resultKind = [
      'Document',
      'Section',
      'FrontMatter',
      'CodeFence',
      'LinkTarget',
      'SymbolMention'
    ].includes(node.kind)
      ? 'Docs'
      : ['Workspace', 'SourceFile'].includes(node.kind)
        ? 'Other'
        : 'Code';
    return {
      id: node.id,
      kind: node.kind,
      label: node.name,
      certainty,
      resultKind,
      path,
      node: { ...node, location }
    };
  }

  fileAt(path: string): FileEntry | undefined {
    for (const file of this.bySource.values()) if (file.relativePath === path) return file;
  }

  typeAt(relativePath: string, offset: number, variants: string[]): QueryItem | undefined {
    let best: QueryItem | undefined;
    const selected = new Set(variants);
    for (const [id, rows] of this.occurrences) {
      const node = this.nodes.get(id)!;
      if (node.kind !== 'Type') continue;
      for (const occurrence of rows) {
        if (!selected.has(occurrence.variantId)) continue;
        for (const location of occurrence.declarations ?? []) {
          const span = location.rawSpan;
          if (
            !span ||
            this.bySource.get(location.sourceId)?.relativePath !== relativePath ||
            span.start > offset ||
            span.end <= offset
          )
            continue;
          if (best && span.length >= best.node!.location!.rawSpan!.length) continue;
          best = {
            ...this.nodeItem(node, selected),
            path: relativePath,
            node: { ...node, location }
          };
        }
      }
    }
    return best;
  }

  async request(request: Selection): Promise<QueryWireReply> {
    const ready = await this.ready;
    if (this.stop.signal.aborted) throw new QueryClientError('QUERY_SESSION_CLOSED');
    const { scope, kind, nodeId, budget } = request;
    const selected = new Set(scope.variantIds);
    if ([...selected].some((id) => !this.variants.has(id)))
      throw new QueryClientError('QUERY_VARIANT_UNKNOWN');
    const combined = selected.size === this.variants.size;
    const selectedProjects = new Set([...selected].map((id) => this.variants.get(id)!.projectId));
    const reply = this.empty(
      { ...ready.snapshot, variantIds: [...selected], variantCount: selected.size },
      request.requestId
    );
    if (kind === 'Status') return reply;
    const maxNodes = budget?.maxNodes ?? 100;
    const maxEdges = budget?.maxEdges ?? 200;
    const project = scope.projectId;
    const visible = new Map<string, QueryItem>();
    const shown = new Set<string>();
    const grouped = new Map<string, string | undefined>();
    const cap = (reason: string) => {
      reply.truncated = true;
      if (!reply.truncationReasons.includes(reason)) reply.truncationReasons.push(reason);
    };
    const match = (node: QueryNode) => {
      if (node.kind === 'Workspace' || node.kind === 'SourceFile') return;
      if (!combined) {
        const occurrences = this.occurrences.get(node.id);
        if (occurrences && !occurrences.some((o) => selected.has(o.variantId))) return;
        const owner = this.ancestor(node.id, 'Project');
        if (owner && !selectedProjects.has(owner)) return;
      }
      if (scope.includeExternal === false && node.kind === 'ExternalSymbol') return;
      if (scope.kind && node.kind !== scope.kind) return;
      if (scope.parentId && node.parentId !== scope.parentId) return;
      if (project && this.ancestor(node.id, 'Project') !== project) return;
      const item = this.nodeItem(node, selected);
      if (scope.resultKinds && !scope.resultKinds.includes(item.resultKind!)) return;
      return item;
    };
    const add = (item: QueryItem) => {
      if (item.certainty === 'Candidate') reply.candidates.push(item);
      else if (item.certainty === 'Unresolved') reply.unresolved.push(item);
      else reply.items.push(item);
    };
    const appendEdge = (edge: QueryEdge, source: string, target: string) => {
      if (shown.has(edge.id)) return;
      if (shown.size >= maxEdges) {
        cap('EDGE_LIMIT');
        return;
      }
      shown.add(edge.id);
      add({
        id: edge.id,
        kind: edge.kind,
        label: edge.kind,
        edge,
        certainty: edge.certainty,
        displaySource: source,
        displayTarget: target,
        path: edge.evidence ? this.bySource.get(edge.evidence.sourceId)?.relativePath : undefined
      });
    };
    const allowed = (edge: QueryEdge) =>
      combined || !edge.variantId || selected.has(edge.variantId);
    if (kind === 'Symbol') {
      for (const id of request.ids ?? (nodeId ? [nodeId] : [])) {
        const node = this.nodes.get(id);
        const item = node && match(node);
        if (!item) continue;
        add(item);
        if (!request.includeDeclarationRows) continue;
        for (const occurrence of this.occurrences.get(id) ?? []) {
          if (!selected.has(occurrence.variantId)) continue;
          for (const [index, location] of (occurrence.declarations ?? []).entries()) {
            if (index >= (request.pageSize ?? 16)) {
              cap('DECLARATION_LIMIT');
              break;
            }
            add({
              id: occurrence.id + '/' + index,
              kind: 'declaration',
              label: node!.name,
              certainty: 'Resolved',
              resultKind: item.resultKind,
              occurrence: { ...occurrence, location, declarations: [location] },
              path: this.bySource.get(location.sourceId)?.relativePath,
              evidence: location
            });
          }
        }
      }
      return reply;
    }
    if (kind === 'Impact' && nodeId) {
      const origin = this.nodes.get(nodeId);
      if (!origin) throw new QueryClientError('QUERY_ENTITY_UNKNOWN');
      visible.set(nodeId, this.nodeItem(origin, selected));
      const incoming = request.dependents;
      const adjacent = incoming ? this.incoming : this.outgoing;
      type Hop = { id: string; occurrence?: QueryOccurrence };
      let frontier: Hop[] = [{ id: nodeId }];
      const expanded = new Set<string>();
      const occurrenceOf = (id: string, occurrenceId: string | undefined) =>
        occurrenceId === undefined
          ? undefined
          : this.occurrences.get(id)?.find((o) => o.id === occurrenceId);
      for (let depth = 0; depth < (budget?.maxDepth ?? 1) && frontier.length; depth++) {
        const next: Hop[] = [];
        for (const { id, occurrence } of frontier) {
          const key = occurrence?.id ?? id;
          if (expanded.has(key)) continue;
          expanded.add(key);
          for (const sourceId of [id, ...(this.children.get(id) ?? [])]) {
            for (const edge of adjacent.get(sourceId) ?? []) {
              if (!allowed(edge) || shown.has(edge.id)) continue;
              if (occurrence) {
                const atSource = incoming ? edge.targetOccurrenceId : edge.sourceOccurrenceId;
                if (
                  id === sourceId
                    ? occurrence.id !== atSource
                    : occurrence.variantId !== occurrenceOf(sourceId, atSource)?.variantId
                )
                  continue;
              }
              const other = incoming ? edge.sourceNodeId : edge.targetNodeId;
              const node = this.nodes.get(other)!;
              const item = match(node);
              if (!item) continue;
              if (shown.size >= maxEdges) {
                cap('EDGE_LIMIT');
                break;
              }
              if (!visible.has(other)) {
                if (visible.size >= maxNodes) {
                  cap('NODE_LIMIT');
                  continue;
                }
                visible.set(other, { ...item, certainty: edge.certainty });
              }
              if (edge.certainty === 'Resolved') {
                const atTarget = incoming ? edge.sourceOccurrenceId : edge.targetOccurrenceId;
                next.push({ id: other, occurrence: occurrenceOf(other, atTarget) });
              }
              appendEdge(edge, incoming ? other : id, incoming ? id : other);
            }
          }
        }
        frontier = next;
      }
    } else {
      const term = request.term?.toLowerCase().trim();
      const page = Math.min(maxNodes, request.pageSize ?? maxNodes);
      const first = Number(request.cursor ?? 0);
      let count = 0;
      for (const node of this.nodes.values()) {
        const item = match(node);
        if (!item) continue;
        if (
          term &&
          ![node.name, node.signature, item.path].some((x) => x?.toLowerCase().includes(term))
        )
          continue;
        if (count++ < first) continue;
        if (visible.size >= page) {
          reply.nextCursor = String(first + page);
          cap('NODE_LIMIT');
          break;
        }
        visible.set(node.id, item);
      }
      if (!request.pageSize) {
        const display = (id: string) => {
          if (visible.has(id)) return id;
          if (!scope.kind) return;
          if (!grouped.has(id)) grouped.set(id, this.ancestor(id, scope.kind));
          const parent = grouped.get(id);
          return parent && visible.has(parent) ? parent : undefined;
        };
        for (const edge of this.edges) {
          if (!allowed(edge) || edge.kind === 'contains') continue;
          const a = display(edge.sourceNodeId);
          const b = display(edge.targetNodeId);
          if (!a || !b || a === b) continue;
          appendEdge(edge, a, b);
          if (reply.truncationReasons.includes('EDGE_LIMIT')) break;
        }
      }
    }
    for (const item of visible.values()) add(item);
    return reply;
  }

  dispose(): void {
    this.stop.abort();
    this.bySource.clear();
    this.nodes.clear();
    this.occurrences.clear();
    this.incoming.clear();
    this.outgoing.clear();
    this.edges.length = 0;
    this.children.clear();
    this.variants.clear();
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
function readIssue(value: unknown): string {
  if (
    !isRecord(value) ||
    typeof value.code !== 'string' ||
    !/^[A-Za-z0-9_.-]{1,100}$/.test(value.code)
  )
    throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  return value.code;
}
function isText(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= 65536;
}
function optionalText(value: unknown): value is string | undefined {
  return value === undefined || isText(value);
}
function location(value: unknown): boolean {
  if (value === undefined) return true;
  if (
    !isRecord(value) ||
    !isText(value.sourceId) ||
    !optionalText(value.sourceVersion) ||
    !optionalText(value.contentHash)
  )
    return false;
  if (value.rawSpan === undefined) return true;
  const span = value.rawSpan;
  return (
    isRecord(span) &&
    [span.start, span.length, span.end].every(
      (part) => Number.isSafeInteger(part) && (part as number) >= 0
    ) &&
    (span.start as number) + (span.length as number) === span.end
  );
}
function occurrenceLocation(value: unknown): boolean {
  return (
    location(value) &&
    (value === undefined ||
      (isRecord(value) &&
        (value.contentHash === undefined ||
          (typeof value.contentHash === 'string' && /^[0-9a-f]{64}$/.test(value.contentHash)))))
  );
}
function occurrence(value: unknown, item: Record<string, unknown>): boolean {
  if (value === undefined) return true;
  if (
    !isRecord(value) ||
    typeof value.id !== 'string' ||
    !/^hocc_[0-9a-f]{64}$/.test(value.id) ||
    typeof value.logicalSymbolId !== 'string' ||
    !/^hsym_[0-9a-f]{64}$/.test(value.logicalSymbolId) ||
    typeof value.variantId !== 'string' ||
    !/^hvar_[0-9a-f]{64}$/.test(value.variantId) ||
    item.kind !== 'declaration' ||
    item.node !== undefined ||
    item.edge !== undefined ||
    (item.id !== value.id &&
      (typeof item.id !== 'string' ||
        !item.id.startsWith(value.id + '/') ||
        !/^(0|[1-9][0-9]{0,2})$/.test(item.id.slice(value.id.length + 1)) ||
        Number(item.id.slice(value.id.length + 1)) >= 500)) ||
    !occurrenceLocation(value.location)
  )
    return false;
  if (value.declarations !== undefined) {
    if (
      !Array.isArray(value.declarations) ||
      value.declarations.length > 500 ||
      !value.declarations.every((entry) => entry !== undefined && occurrenceLocation(entry))
    )
      return false;
    const keys = value.declarations.map(locationKey);
    if (
      new Set(keys).size !== keys.length ||
      (value.location !== undefined && !keys.includes(locationKey(value.location)))
    )
      return false;
  }
  return true;
}

function locationKey(value: unknown): string {
  const entry = value as QueryLocation;
  return JSON.stringify([
    entry.sourceId,
    entry.sourceVersion,
    entry.contentHash,
    entry.rawSpan?.start,
    entry.rawSpan?.length,
    entry.rawSpan?.end
  ]);
}

/** The transport and focused boundary tests use the same bounded wire validator. */
export function validateQueryReply(value: unknown): QueryWireReply {
  if (!isRecord(value)) throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  const snapshot = value.snapshot;
  if (
    value.apiVersion !== '1' ||
    !isText(value.requestId) ||
    !isRecord(snapshot) ||
    !isText(snapshot.workspaceId) ||
    !isText(snapshot.id) ||
    !Number.isSafeInteger(snapshot.generation) ||
    (snapshot.generation as number) < 0 ||
    (snapshot.resultFilterVersion !== undefined &&
      (!Number.isSafeInteger(snapshot.resultFilterVersion) ||
        (snapshot.resultFilterVersion as number) < 1)) ||
    (snapshot.namespaceBrowseVersion !== undefined &&
      (!Number.isSafeInteger(snapshot.namespaceBrowseVersion) ||
        (snapshot.namespaceBrowseVersion as number) < 1)) ||
    (snapshot.symbolDeclarationRowsVersion !== undefined &&
      (!Number.isSafeInteger(snapshot.symbolDeclarationRowsVersion) ||
        (snapshot.symbolDeclarationRowsVersion as number) < 1)) ||
    !Number.isSafeInteger(snapshot.variantCount) ||
    !Array.isArray(snapshot.variantIds) ||
    snapshot.variantIds.length > 64 ||
    (snapshot.variantCount as number) < snapshot.variantIds.length ||
    !snapshot.variantIds.every(isText) ||
    new Set(snapshot.variantIds).size !== snapshot.variantIds.length ||
    !['CompleteWithinScope', 'Partial', 'Failed'].includes(String(snapshot.coverage)) ||
    !['unverified', 'dirty', 'verified-current'].includes(String(snapshot.freshness)) ||
    typeof value.truncated !== 'boolean' ||
    !Array.isArray(value.truncationReasons) ||
    !value.truncationReasons.every((x) => typeof x === 'string') ||
    !Array.isArray(value.diagnostics) ||
    !Array.isArray(value.errors) ||
    !optionalText(value.nextCursor) ||
    ![value.items, value.candidates, value.unresolved].every(
      (x) => Array.isArray(x) && x.length <= 1500
    )
  )
    throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  for (const item of [
    ...(value.items as unknown[]),
    ...(value.candidates as unknown[]),
    ...(value.unresolved as unknown[])
  ]) {
    if (
      !isRecord(item) ||
      !isText(item.id) ||
      item.id.length > 256 ||
      typeof item.label !== 'string' ||
      typeof item.kind !== 'string' ||
      !['Resolved', 'Candidate', 'Unresolved'].includes(String(item.certainty)) ||
      !optionalText(item.path) ||
      !optionalText(item.reason) ||
      (item.resultKind !== undefined &&
        !['Code', 'Docs', 'Other'].includes(String(item.resultKind))) ||
      !location(item.evidence) ||
      !occurrence(item.occurrence, item) ||
      (item.node !== undefined &&
        (!isRecord(item.node) ||
          item.node.id !== item.id ||
          typeof item.node.kind !== 'string' ||
          typeof item.node.name !== 'string' ||
          !optionalText(item.node.parentId) ||
          !optionalText(item.node.signature) ||
          !location(item.node.location))) ||
      (item.edge !== undefined &&
        (!isRecord(item.edge) ||
          item.edge.id !== item.id ||
          typeof item.edge.sourceNodeId !== 'string' ||
          typeof item.edge.targetNodeId !== 'string' ||
          !isText(item.edge.kind) ||
          !isText(item.edge.producer) ||
          !optionalText(item.edge.sourceOccurrenceId) ||
          !optionalText(item.edge.targetOccurrenceId) ||
          !optionalText(item.edge.variantId) ||
          !location(item.edge.evidence) ||
          !['Resolved', 'Candidate', 'Unresolved'].includes(String(item.edge.certainty))))
    )
      throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  }
  for (const [items, certainty] of [
    [value.items, 'Resolved'],
    [value.candidates, 'Candidate'],
    [value.unresolved, 'Unresolved']
  ] as const) {
    if (!(items as QueryItem[]).every((item) => item.certainty === certainty))
      throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  }
  for (const issue of [...value.errors, ...value.diagnostics]) {
    readIssue(issue);
    if (!isRecord(issue) || typeof issue.message !== 'string')
      throw new QueryClientError('QUERY_PROTOCOL_INVALID');
  }
  return value as unknown as QueryWireReply;
}
