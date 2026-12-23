import type { Projection } from '../view/protocolV2';
import { sanitizeSingleLine } from '../security/paths';

function labelText(value: string) {
  return sanitizeSingleLine(value).replace(
    /["`<>|&]/g,
    (character) => '#' + character.charCodeAt(0) + ';'
  );
}

export function buildMermaid(input: Pick<Projection, 'nodes' | 'edges'>): string {
  const lines = ['flowchart LR'];
  const ids = new Map<string, string>();
  const alias = (id: string): string => {
    const existing = ids.get(id);
    if (existing) {
      return existing;
    }

    const next = `n${ids.size + 1}`;
    ids.set(id, next);
    return next;
  };

  for (const node of input.nodes) {
    const label = labelText(node.name);
    lines.push(`  ${alias(node.id)}["${label}"]`);
  }

  for (const edge of input.edges) {
    const label = labelText(edge.kinds.join(', ') || edge.basis);
    const arrow =
      edge.certainty === 'Candidate' || edge.certainty === 'Unresolved' ? '-.->' : '-->';
    lines.push(`  ${alias(edge.sourceId)} ${arrow}|${label}| ${alias(edge.targetId)}`);
  }

  return `${lines.join('\n')}\n`;
}
