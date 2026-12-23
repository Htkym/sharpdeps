import { expect, it } from 'vitest';
import { buildMermaid } from '../../src/export/contextExport';

it('renders distinct saved identities and marks tentative relations', () => {
  const data: Parameters<typeof buildMermaid>[0] = {
    nodes: [
      { id: 'first', name: 'Same', granularity: 'type' },
      { id: 'second', name: 'Same', granularity: 'type' }
    ],
    edges: [
      {
        id: 'ea',
        sourceId: 'first',
        targetId: 'second',
        basis: 'savedIndex',
        kinds: ['calls'],
        certainty: 'Resolved',
        inCycle: false,
        evidenceCount: 1
      },
      {
        id: 'eb',
        sourceId: 'second',
        targetId: 'first',
        basis: 'savedIndex',
        kinds: ['mentions_symbol'],
        certainty: 'Candidate',
        inCycle: false,
        evidenceCount: 1
      }
    ]
  };
  const result = buildMermaid(data);
  expect(result).toContain('n1 -->|calls| n2');
  expect(result).toContain('n2 -.->|mentions_symbol| n1');
  expect(result).not.toContain('first');
});
