import { readFile } from 'node:fs/promises';
import * as path from 'node:path';

export async function resolveParentSolution(target: string): Promise<string> {
  if (path.extname(target).toLowerCase() !== '.slnf') return target;

  const bytes = await readFile(target);
  const encoding =
    bytes[0] === 0xff && bytes[1] === 0xfe
      ? 'utf-16le'
      : bytes[0] === 0xfe && bytes[1] === 0xff
        ? 'utf-16be'
        : 'utf-8';
  const text = new TextDecoder(encoding, { fatal: true }).decode(bytes);
  const parent: unknown = JSON.parse(text).solution?.path;
  if (typeof parent !== 'string' || !/\.slnx?$/i.test(parent))
    throw new Error('The .slnf filter must name a parent solution.');
  return path.resolve(path.dirname(target), parent.replace(/\\/g, '/'));
}
