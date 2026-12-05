import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { ReportStore } from '../../src/analyzer/reportStore';
import type { EvidenceRecord } from '../../src/analyzer/reportV2';
import { IDS, makeEvidence, makeSnapshot } from '../helpers/reportV2Fixtures';

const otherId = 'rel_f000000000000001';
const reportFileName = 'report-v3.json';
const fileName = 'evidence.ndjson';

async function readGroups(
  groups: EvidenceRecord[][],
  check: (store: ReportStore, id: string) => Promise<void>,
  { bom = false, trailingLf = true, reverseIndex = false } = {}
) {
  let text = bom ? '\ufeff' : '';
  const relations = groups.map((group) => {
    const startByte = Buffer.byteLength(text);
    text += group.map((record) => JSON.stringify(record)).join('\n') + '\n';
    return { relationId: group[0].relationId, startByte, count: group.length };
  });
  if (!trailingLf && groups.length) text = text.slice(0, -1);
  if (bom && relations.length) relations[0].startByte = 0;
  const base = makeSnapshot();
  const snapshot = makeSnapshot({
    schemaVersion: 3,
    relations: relations.map(({ relationId, count }) => ({
      ...base.relations[0],
      id: relationId,
      evidenceCount: count
    })),
    evidenceIndex: {
      format: 'ndjson',
      fileName,
      byteLength: Buffer.byteLength(text),
      relations: reverseIndex ? relations.reverse() : relations
    }
  });
  const directory = await mkdtemp(join(tmpdir(), 'sd-report-jsonl-'));
  try {
    await writeFile(join(directory, fileName), text);
    await writeFile(join(directory, reportFileName), JSON.stringify(snapshot));
    const store = new ReportStore();
    const report = await store.register({ directory, reportFileName });
    await check(store, report.analysisId);
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
}

describe('report v3 JSON Lines reader', () => {
  it('registers an empty sidecar', async () => {
    await readGroups([], async (store, id) => {
      expect(store.getReport(id).evidenceIndex?.relations).toEqual([]);
    });
  });

  it.each([true, false])('reads the last record with trailing LF=%s', async (trailingLf) => {
    const record = makeEvidence();
    await readGroups(
      [[record]],
      async (store, id) => {
        expect((await store.getEvidencePage(id, IDS.relation)).items).toEqual([record]);
      },
      { trailingLf }
    );
  });

  it('handles a UTF-8 BOM and offsets into later groups', async () => {
    const first = makeEvidence();
    const second = makeEvidence({ relationId: otherId });
    await readGroups(
      [[first], [second]],
      async (store, id) => {
        expect((await store.getEvidencePage(id, IDS.relation)).items).toEqual([first]);
        expect((await store.getEvidencePage(id, otherId)).items).toEqual([second]);
      },
      { bom: true }
    );
  });

  it('uses physical byte offsets independently of index sort order', async () => {
    const first = makeEvidence();
    const second = makeEvidence({ relationId: otherId });
    await readGroups(
      [[first], [second]],
      async (store, id) => {
        expect((await store.getEvidencePage(id, otherId)).items).toEqual([second]);
        expect((await store.getEvidencePage(id, IDS.relation)).items).toEqual([first]);
      },
      { reverseIndex: true }
    );
  });

  it('pages Japanese mid-group text across a UTF-8 buffer boundary', async () => {
    const first = makeEvidence({ snippet: '' });
    const second = makeEvidence({ id: 'ev_f000000000000001', snippet: '日本語' });
    first.snippet = 'x'.repeat(
      65535 -
        Buffer.byteLength(JSON.stringify(first) + '\n') -
        Buffer.byteLength(JSON.stringify(second).split('日')[0])
    );
    const last = makeEvidence({ relationId: otherId });
    await readGroups([[first, second], [last]], async (store, id) => {
      const page = await store.getEvidencePage(id, IDS.relation, { limit: 1 });
      expect(page.items).toEqual([first]);
      expect(page.nextCursor).toEqual(expect.any(String));
      expect(
        (await store.getEvidencePage(id, IDS.relation, { cursor: page.nextCursor! })).items
      ).toEqual([second]);
      expect((await store.getEvidencePage(id, otherId)).items).toEqual([last]);
    });
  });
});
