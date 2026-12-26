//
// The protocol carries analysis ids and summary fields; the renderer wants labels and
// flags. This module is the only place that decides how a summary becomes a graph node,
// and it is pure so the mapping is unit-testable without a DOM.

import type { EntitySummary, Projection } from '../../src/view/protocolV2';
import type { GraphEdgeInput, GraphNodeInput, GraphProjection, NodeKind } from './types';

export function toGraphProjection(projection: Projection, scopeLabel: string): GraphProjection {
  return {
    scopeLabel,
    granularity: projection.granularity,
    nodes: projection.nodes.map(toNode),
    edges: projection.edges.map(toEdge),
    totalNodeCount: projection.totalNodeCount,
    totalEdgeCount: projection.totalEdgeCount,
    truncated: projection.truncated
  };
}

function toNode(node: EntitySummary): GraphNodeInput {
  return {
    id: node.id,
    label: node.name,
    sublabel: sublabelOf(node),
    sublabelKind:
      (!node.projectName ||
        node.projectName.trim().toLowerCase() === node.name.trim().toLowerCase()) &&
      node.kind?.trim().toLowerCase() !== node.name.trim().toLowerCase()
        ? node.kind
        : undefined,
    kind: kindOf(node),
    projectKind: node.projectKind ?? (node.granularity === 'project' ? node.kind : undefined),
    inCycle: node.inCycle === true,
    hops: node.hops,
    category: node.category,
    isExternal: node.isExternal === true,
    isGenerated: node.isGenerated === true
  };
}

export function projectKindColor(kind: string): string {
  const colors: Record<string, string> = {
    web: 'var(--vscode-charts-blue, #3794ff)',
    library: 'var(--vscode-charts-purple, #b180d7)',
    test: 'var(--vscode-charts-green, #89d185)',
    route: 'var(--vscode-charts-orange, #d18616)',
    doc: 'var(--vscode-charts-purple, #b180d7)',
    code: 'var(--vscode-charts-blue, #3794ff)',
    desktop: 'var(--vscode-charts-orange, #d18616)',
    app: 'var(--vscode-charts-yellow, #cca700)'
  };
  return colors[kind] ?? 'var(--vscode-descriptionForeground, #a0a0a0)';
}

function kindOf(node: EntitySummary): NodeKind {
  return node.granularity;
}

function sublabelOf(node: EntitySummary): string | undefined {
  const parts: string[] = [];
  const label = node.name.trim().toLowerCase();
  if (node.projectName && node.projectName.trim().toLowerCase() !== label) {
    parts.push(node.projectName);
  } else if (node.kind && node.kind.trim().toLowerCase() !== label) {
    parts.push(node.kind);
  }

  if (node.isExternal) {
    parts.push('External');
  }

  return parts.length > 0 ? parts.join(' ・ ') : undefined;
}

function toEdge(edge: Projection['edges'][number]): GraphEdgeInput {
  return {
    id: edge.id,
    sourceId: edge.sourceId,
    targetId: edge.targetId,
    kinds: edge.kinds,
    basis: edge.basis,
    evidenceCount: edge.evidenceCount,
    inCycle: edge.inCycle,
    generatedEvidenceCount: edge.generatedEvidenceCount,
    publicSurfaceEvidenceCount: edge.publicSurfaceEvidenceCount
  };
}

/**
 * A stable key for "the same graph": layout and camera are only recalculated when this
 * changes. Selection and inspector changes never affect it, so they never re-run ELK.
 */
export function projectionKey(projection: GraphProjection): string {
  return JSON.stringify({
    granularity: projection.granularity,
    scopeLabel: projection.scopeLabel,
    nodes: projection.nodes.map((node) => [
      node.id,
      node.label,
      node.sublabel,
      node.inCycle,
      node.hops,
      node.category
    ]),
    edges: projection.edges.map((edge) => [edge.id, edge.sourceId, edge.targetId, edge.inCycle])
  });
}
