const { test, expect } = require('@playwright/test');

const analysisId = 'an_0000000000000001';
const queryMetadata = {
  provider: 'savedIndex',
  workspaceId: 'workspace',
  snapshotId: 'snapshot',
  generation: 3,
  variantIds: ['variant'],
  coverage: 'CompleteWithinScope',
  freshness: 'unverified',
  truncated: false,
  truncationReasons: [],
  diagnostics: [],
  returnedCount: 2,
  totalKind: 'returned',
  candidateCount: 0,
  unresolvedCount: 0
};
const send = (page, message) =>
  page.evaluate((data) => window.dispatchEvent(new MessageEvent('message', { data })), {
    analysisId,
    ...message
  });

function entity(name, n, kind = 'Type', extra = {}) {
  const group = kind === 'Project';
  return {
    id: (group ? 'prj_' : 'ty_') + String(n).repeat(16),
    name,
    granularity: group ? 'project' : 'type',
    kind,
    certainty: 'Resolved',
    ...extra
  };
}
function edge(source, target, n, inCycle = false) {
  return {
    id: 'rel_' + String(n).repeat(16),
    sourceId: source.id,
    targetId: target.id,
    basis: 'savedIndex',
    kinds: ['calls'],
    evidenceCount: 1,
    certainty: 'Resolved',
    inCycle
  };
}

async function requested(page, kind, granularity) {
  const latest = () =>
    page.locator('#app').evaluate((root) =>
      root.dataset.hostMessages
        .split('\n')
        .map(JSON.parse)
        .filter((m) => m.type === 'getProjection')
        .at(-1)
    );
  await expect.poll(latest).toMatchObject({ analysisId, scope: { kind }, granularity });
  return latest();
}

async function project(page, request, nodes, edges, cycleGroups = []) {
  await send(page, {
    type: 'projection',
    requestId: request.requestId,
    projection: {
      granularity: request.granularity,
      scope: request.scope,
      nodes,
      edges,
      cycleGroups,
      totalNodeCount: nodes.length,
      totalEdgeCount: edges.length,
      truncated: false,
      queryMetadata
    }
  });
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/tests/webview/fixtures/shell-fixture.html');
  await send(page, {
    type: 'analysisComplete',
    queryMetadata,
    target: { name: 'Saved', relativePath: '' },
    capabilities: {
      typeGraph: true,
      cycleWitness: true,
      search: true,
      evidence: true,
      generatedDocuments: false
    }
  });
});

test('saved cycles use the verified witness, highlight only cycle edges and isolate the group', async ({
  page
}) => {
  const root = await requested(page, 'root', 'project');
  const a = entity('Core', 1, 'Project', { inCycle: true });
  const b = entity('IO', 2, 'Project', { inCycle: true });
  const c = entity('Common', 3, 'Project');
  const ab = edge(a, b, 1, true),
    ba = edge(b, a, 2, true),
    bc = edge(b, c, 3);
  const cycle = {
    id: 'cyc_0000000000000000',
    scope: 'project',
    basis: 'savedIndex',
    memberIds: [a.id, b.id],
    internalRelationIds: [ab.id, ba.id],
    witness: { memberIds: [a.id, b.id, a.id], relationIds: [ab.id, ba.id] }
  };
  await project(page, root, [a, b, c], [ab, ba, bc], [cycle]);
  await expect(page.locator('g.node.in-cycle')).toHaveCount(2);
  await expect(page.locator('g.edge.in-cycle')).toHaveCount(2);
  await page.locator('#sd-tab-cycles').click();
  await expect(page.locator('.sd-cycle-path')).toContainText('Core');
  await page.getByRole('button', { name: 'Show this cycle' }).click();
  const focus = await requested(page, 'cycle', 'project');
  expect(focus.scope.id).toBe(cycle.id);
  await project(page, focus, [a, b], [ab, ba], [cycle]);
  await expect(page.locator('g.node')).toHaveCount(2);
});

test('impact and path show categories and shortest distances, ignoring superseded routes', async ({
  page
}) => {
  await page.locator('#sd-granularity').selectOption('type');
  const root = await requested(page, 'root', 'type');
  const a = entity('Store', 1),
    b = entity('SaveTest', 2, 'Member'),
    c = entity('/orders', 3, 'Route'),
    d = entity('Orders.md', 4, 'Document');
  await project(page, root, [a, b], [edge(b, a, 1)]);
  await page.locator('g.node[data-id="' + a.id + '"]').click();
  await page.getByRole('button', { name: 'Show impact' }).click();
  const impact = await requested(page, 'impact', 'type');
  expect(impact.scope).toMatchObject({ id: a.id, depth: 8 });
  await project(
    page,
    impact,
    [
      { ...a, category: 'code', hops: 0 },
      { ...b, category: 'test', hops: 1 },
      { ...c, category: 'route', hops: 2 },
      { ...d, category: 'doc', hops: 8 }
    ],
    [edge(b, a, 1), edge(a, c, 2), edge(d, a, 3)]
  );
  await expect(page.locator('g.node[data-category="test"] .node-badge')).toHaveText('1 hop');
  await expect(page.locator('g.node[data-category="route"] .node-sublabel')).toHaveText('Route');
  await expect(page.locator('.sd-tree-row [data-category="doc"]')).toHaveText('Markdown · 8 hops');
  await page.getByRole('combobox', { name: 'Shortest path to…' }).selectOption(c.id);
  const path = await requested(page, 'shortestPath', 'type');
  expect(path.scope).toMatchObject({ id: a.id, targetId: c.id, depth: 8 });
  await expect(page.locator('#sd-depth')).toHaveValue('8');
  await project(
    page,
    path,
    [
      { ...a, category: 'code', hops: 0 },
      { ...c, category: 'route', hops: 1 }
    ],
    [edge(a, c, 2)]
  );
  await project(page, impact, [d], []);
  await expect(page.locator('g.node')).toHaveCount(2);
  await expect(page.locator('g.node[data-category="route"] .node-badge')).toHaveText('1 hop');
  await send(page, {
    type: 'reveal',
    entityId: a.id,
    granularity: 'type',
    scope: { kind: 'dependencies', id: a.id, depth: 1, dirtyRemapped: true }
  });
  await requested(page, 'dependencies', 'type');
  await expect(page.locator('.sd-dirty-banner')).toContainText('dirty-remapped');
  await page.locator('#sd-back').click();
  await expect(page.locator('.sd-dirty-banner')).toBeHidden();
});
