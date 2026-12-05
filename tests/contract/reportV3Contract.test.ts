import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import Ajv2020 from 'ajv/dist/2020';
import { describe, expect, it } from 'vitest';
import { translate } from '../../media/app/i18n';
import { entitiesOf } from '../../src/analyzer/graphProjection';
import { ReportStore } from '../../src/analyzer/reportStore';
import { validateSnapshot } from '../../src/analyzer/reportV2Validation';
import { makeSnapshot } from '../helpers/reportV2Fixtures';

const schema = JSON.parse(readFileSync('schemas/report-v3.schema.json', 'utf8'));
const validateSchema = new Ajv2020({ strict: false }).compile(schema);

describe('report v3 acceptance', () => {
  it('reads union reports', async () => {
    const snapshot = makeSnapshot({
      schemaVersion: 3,
      relations: [],
      evidenceIndex: {
        format: 'ndjson',
        fileName: 'evidence.ndjson',
        byteLength: 0,
        relations: []
      }
    });
    Object.assign(snapshot.types[0], { name: 'Result', fullName: 'App.Result', kind: 'union' });
    expect(validateSchema(snapshot), JSON.stringify(validateSchema.errors)).toBe(true);
    expect(validateSnapshot(snapshot).ok).toBe(true);

    const directory = await mkdtemp(join(tmpdir(), 'sharpdeps-report-v3-'));
    try {
      await writeFile(join(directory, 'report-v3.json'), JSON.stringify(snapshot));
      await writeFile(join(directory, 'evidence.ndjson'), '');
      const registered = await new ReportStore().register({
        directory,
        reportFileName: 'report-v3.json'
      });
      expect(entitiesOf(registered, 'type')).toContainEqual(
        expect.objectContaining({ name: 'Result', kind: 'union' })
      );
    } finally {
      await rm(directory, { recursive: true, force: true });
    }
  });

  it('labels unions in English and Japanese', () => {
    expect(translate('en', 'union')).toBe('union');
    expect(translate('ja', 'union')).toBe('ユニオン');
  });

  it('guides v2 re-analysis', async () => {
    const snapshot = makeSnapshot();
    expect(validateSchema(snapshot)).toBe(false);
    const directory = await mkdtemp(join(tmpdir(), 'sharpdeps-report-v2-'));
    try {
      await writeFile(join(directory, 'report-v2.json'), JSON.stringify(snapshot));
      await expect(
        new ReportStore().register({ directory, reportFileName: 'report-v2.json' })
      ).rejects.toThrow('Re-analyze the original target');
      await expect(
        new ReportStore({}, 'ja').register({ directory, reportFileName: 'report-v2.json' })
      ).rejects.toThrow('元の対象を再解析してレポート v3 を作成してください。');
    } finally {
      await rm(directory, { recursive: true, force: true });
    }
  });
});
