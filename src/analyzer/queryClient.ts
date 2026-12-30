import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import * as path from 'node:path';
import type { ProjectionCycleGroup } from '../view/protocolV2';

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
  inCycle?: boolean;
  hops?: number;
  category?: 'test' | 'route' | 'doc' | 'code';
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
  cycleWitness?: boolean;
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
  cycleGroups?: ProjectionCycleGroup[];
  contentHash?: string;
  generatedSource?: string;
  diagnostics: { code: string; message: string }[];
  errors: { code: string; message: string }[];
}
export interface SavedQueryClient {
  readonly ready: Promise<QueryWireReply>;
  request(request: Selection): Promise<QueryWireReply>;

  dispose(): void | Promise<void>;
}

export class QueryClientError extends Error {
  constructor(public readonly code: string) {
    super(`Saved Query failed (${code}).`);
  }
}

export interface Selection extends Record<string, unknown> {
  kind:
    'Status' | 'Browse' | 'Search' | 'Impact' | 'Symbol' | 'TypeAt' | 'File' | 'GeneratedSource';
  requestId: string;
  scope: {
    variantIds: string[];
    kind?: string;
    projectId?: string;
    parentId?: string;
    cycleId?: string;
    cyclesOnly?: boolean;
    resultKinds?: string[];
    includeExternal?: boolean;
  };
  freshness?: 'AllowStale';
  pageSize?: number;
  term?: string;
  cursor?: string;
  ids?: string[];
  nodeId?: string;
  path?: string;
  offset?: number;
  text?: string;
  lens?: 'impact' | 'shortestPath';
  targetId?: string;
  gitDiff?: string;
  dependents?: boolean;
  includeDeclarationRows?: boolean;
  budget?: { maxNodes: number; maxEdges: number; maxDepth: number };
}

function requireValue(condition: unknown): asserts condition {
  if (!condition) throw new QueryClientError('QUERY_PROTOCOL_INVALID');
}

export class QueryClient implements SavedQueryClient {
  readonly ready: Promise<QueryWireReply>;
  private child?: ReturnType<typeof spawn>;
  private closed = Promise.resolve();
  private disposed = false;
  private readonly pending = new Map<
    string,
    {
      resolve: (reply: QueryWireReply) => void;
      reject: (error: QueryClientError) => void;
      timer: ReturnType<typeof setTimeout>;
    }
  >();

  constructor(
    private readonly options: {
      dotnetPath: string;
      cliPath: string;
      root: string;
      cwd: string;
      timeoutSeconds: number;
      trusted?: boolean;
      index?: string;
    }
  ) {
    if (
      ![options.dotnetPath, options.cliPath, options.root, options.cwd].every(
        (v) => path.isAbsolute(v) && !v.includes('\0')
      ) ||
      path.extname(options.cliPath).toLowerCase() !== '.dll' ||
      (options.index !== undefined && (!options.index || options.index.includes('\0'))) ||
      !Number.isInteger(options.timeoutSeconds) ||
      options.timeoutSeconds < 1 ||
      options.timeoutSeconds > 3600
    )
      throw new QueryClientError('QUERY_ARGUMENT_INVALID');
    this.ready = this.send({ requestId: 'ready', kind: 'Status', scope: { variantIds: [] } });
  }

  private connect() {
    const { dotnetPath, cliPath, root, cwd, trusted, index } = this.options;
    const child = spawn(
      dotnetPath,
      [
        cliPath,
        'relations',
        '--serve-query',
        '--root',
        root,
        ...(trusted ? ['--trusted'] : []),
        ...(index ? ['--index', index] : [])
      ],
      { cwd, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] }
    );
    this.child = child;
    this.closed = new Promise<void>((resolve) => child.once('close', () => resolve()));
    const ended = () => {
      if (this.child === child) this.close('QUERY_CLI_UNAVAILABLE');
    };
    child.on('error', ended);
    child.on('close', ended);
    child.stdin.on('error', ended);
    child.stdout.on('error', ended);
    let chunks: Buffer[] = [];
    let length = 0;
    child.stdout.on('data', (chunk: Buffer) => {
      if (this.child !== child) return;
      try {
        for (let start = 0; start < chunk.length;) {
          const lf = chunk.indexOf(10, start);
          const part = chunk.subarray(start, lf < 0 ? chunk.length : lf);
          length += part.length;
          requireValue(length <= 16 * 1024 * 1024);
          chunks.push(part);
          if (lf < 0) return;
          const body = new TextDecoder('utf-8', { fatal: true }).decode(
            Buffer.concat(chunks, length)
          );
          chunks = [];
          length = 0;
          start = lf + 1;
          const data: unknown = JSON.parse(body);
          requireValue(isRecord(data) && data.apiVersion === '1' && isText(data.requestId));
          const pending = this.pending.get(data.requestId);
          requireValue(pending);
          const error =
            Array.isArray(data.errors) && data.errors.length
              ? new QueryClientError(readIssue(data.errors[0]))
              : undefined;
          const reply = error ? undefined : validateQueryReply(data);
          clearTimeout(pending.timer);
          this.pending.delete(data.requestId);
          if (error) pending.reject(error);
          else pending.resolve(reply!);
        }
      } catch {
        this.close('QUERY_PROTOCOL_INVALID');
      }
    });
    return child;
  }

  private send(request: Selection): Promise<QueryWireReply> {
    return new Promise((resolve, reject) => {
      if (this.disposed) throw new QueryClientError('QUERY_SESSION_CLOSED');
      if (
        !request.requestId ||
        request.requestId.length > 128 ||
        this.pending.has(request.requestId)
      )
        throw new QueryClientError('QUERY_ARGUMENT_INVALID');
      const body = JSON.stringify(request);
      if (Buffer.byteLength(body) > 64 * 1024) throw new QueryClientError('QUERY_INPUT_LIMIT');
      if (this.pending.size >= 64) throw new QueryClientError('QUERY_SESSION_LIMIT');
      const child = this.child ?? this.connect();
      const timer = setTimeout(
        () => this.close('QUERY_TIMEOUT'),
        this.options.timeoutSeconds * 1000
      );
      this.pending.set(request.requestId, { resolve, reject, timer });
      child.stdin!.write(body + '\n');
    });
  }

  async request(request: Selection): Promise<QueryWireReply> {
    await this.ready;
    return this.send(request);
  }

  private close(code: string): void {
    const child = this.child;
    this.child = undefined;
    child?.stdin?.end();
    if (code !== 'QUERY_SESSION_CLOSED' || this.pending.size) child?.kill();
    for (const { timer, reject } of this.pending.values()) {
      clearTimeout(timer);
      reject(new QueryClientError(code));
    }
    this.pending.clear();
  }

  dispose(): Promise<void> {
    this.disposed = true;
    this.close('QUERY_SESSION_CLOSED');
    return this.closed;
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

function cycleGroups(value: unknown): boolean {
  const ids = (list: unknown, max: number) =>
    Array.isArray(list) && list.length <= max && list.every(isText);
  return (
    Array.isArray(value) &&
    value.length <= 500 &&
    value.every(
      (group) =>
        isRecord(group) &&
        isText(group.id) &&
        /^cyc_[0-9a-f]{16}$/.test(group.id) &&
        (group.scope === 'project' || group.scope === 'namespace') &&
        group.basis === 'savedIndex' &&
        ids(group.memberIds, 500) &&
        ids(group.internalRelationIds, 1000) &&
        typeof group.truncated === 'boolean' &&
        (group.witness == null ||
          (isRecord(group.witness) &&
            ids(group.witness.memberIds, 501) &&
            ids(group.witness.relationIds, 500)))
    )
  );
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
    (snapshot.cycleWitness !== undefined && typeof snapshot.cycleWitness !== 'boolean') ||
    (value.cycleGroups !== undefined && !cycleGroups(value.cycleGroups)) ||
    (value.contentHash !== undefined &&
      (!isText(value.contentHash) || !/^[0-9a-f]{64}$/.test(value.contentHash))) ||
    (value.generatedSource !== undefined &&
      (typeof value.generatedSource !== 'string' ||
        value.generatedSource.includes('\0') ||
        Buffer.byteLength(value.generatedSource) > 2 * 1024 * 1024 ||
        createHash('sha256').update(value.generatedSource).digest('hex') !== value.contentHash)) ||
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
      !optionalText(item.displaySource) ||
      !optionalText(item.displayTarget) ||
      (item.inCycle !== undefined && typeof item.inCycle !== 'boolean') ||
      (item.hops !== undefined &&
        (typeof item.hops !== 'number' ||
          !Number.isInteger(item.hops) ||
          item.hops < 0 ||
          item.hops > 8)) ||
      (item.category !== undefined &&
        !['test', 'route', 'doc', 'code'].includes(String(item.category))) ||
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
