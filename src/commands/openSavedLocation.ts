import * as vscode from 'vscode';
import {
  readSavedSource,
  savedEditorSpan,
  SavedSourceError,
  type SavedSourceLocation
} from '../security/savedSource';

const scheme = 'sharpdeps-generated';
const previews = new Map<string, { text: string }>();

export function registerGeneratedSources() {
  return vscode.workspace.registerTextDocumentContentProvider(scheme, {
    provideTextDocumentContent: (uri) =>
      vscode.workspace.isTrusted ? previews.get(uri.toString())?.text : undefined
  });
}

/** The current session and trust are checked at every asynchronous editor boundary. */
export async function openSavedLocation(
  location: SavedSourceLocation & { generatedSource?: string },
  current: (opened?: vscode.TextEditor) => boolean,
  lines?: { startLine: number; endLine: number }
): Promise<void> {
  const check = (opened?: vscode.TextEditor) => {
    if (!current(opened)) throw new SavedSourceError('QUERY_ANALYSIS_EXPIRED');
    if (!vscode.workspace.isTrusted) throw new SavedSourceError('QUERY_SOURCE_TRUST_REQUIRED');
  };
  check();
  const { generatedSource, relativePath, contentHash } = location;
  let document: vscode.TextDocument;
  let text: string;
  if (generatedSource === undefined) {
    const source = await readSavedSource(location);
    check();
    text = source.text;
    document = await vscode.workspace.openTextDocument(vscode.Uri.file(source.filePath));
  } else {
    text = generatedSource;
    const uri = vscode.Uri.from({ scheme, path: '/' + contentHash + '/' + relativePath });
    const preview = { text };
    const key = uri.toString();
    previews.set(key, preview);
    try {
      document = await vscode.workspace.openTextDocument(uri);
    } finally {
      if (previews.get(key) === preview) previews.delete(key);
    }
  }
  check();
  if (document.isDirty) throw new SavedSourceError('QUERY_SOURCE_DIRTY');
  const span = savedEditorSpan(text, document.getText(), location.span);
  if (
    lines &&
    (!Number.isSafeInteger(lines.startLine) ||
      !Number.isSafeInteger(lines.endLine) ||
      lines.startLine < 1 ||
      lines.startLine > lines.endLine ||
      lines.endLine > document.lineCount)
  )
    throw new SavedSourceError('QUERY_SOURCE_SPAN');
  // Detect replacement during openTextDocument before presenting the editor.
  if (generatedSource === undefined) await readSavedSource(location);
  check();
  if (document.isDirty) throw new SavedSourceError('QUERY_SOURCE_DIRTY');
  savedEditorSpan(text, document.getText(), location.span);
  const editor = await vscode.window.showTextDocument(document, { preview: false });
  check(editor);
  if (document.isDirty) throw new SavedSourceError('QUERY_SOURCE_DIRTY');
  savedEditorSpan(text, document.getText(), location.span);
  const range = lines
    ? new vscode.Range(
        document.lineAt(lines.startLine - 1).range.start,
        document.lineAt(lines.endLine - 1).range.end
      )
    : new vscode.Range(document.positionAt(span.start), document.positionAt(span.end));
  editor.selection = new vscode.Selection(range.start, range.end);
  editor.revealRange(range, vscode.TextEditorRevealType.InCenterIfOutsideViewport);
}
