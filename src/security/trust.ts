// Pure so the policy is testable without VS Code: an untrusted workspace must not run
// the analyzer (it evaluates MSBuild and project logic) or restore anything executable.
// Reading a stored result and showing it is data-only and stays allowed.

export interface TrustDecision {
  allowed: boolean;
  message?: string;
  /** Action the caller should offer when access is refused. */
  action?: 'manageTrust';
}

export function trustDecision(isTrusted: boolean): TrustDecision {
  if (isTrusted) {
    return { allowed: true };
  }

  return {
    allowed: false,
    message:
      'SharpDeps: このワークスペースは信頼されていません。解析はMSBuildの評価とプロジェクトのロジックを実行するため、信頼したうえで実行してください。',
    action: 'manageTrust'
  };
}

export function readRevealUri(
  uri: Pick<import('vscode').Uri, 'scheme' | 'authority' | 'path' | 'query' | 'fragment'>,
  trusted: boolean,
  scheme: string,
  extensionId: string
) {
  if (
    !trusted ||
    uri.scheme !== scheme ||
    uri.authority.toLowerCase() !== extensionId.toLowerCase() ||
    uri.path !== '/reveal' ||
    uri.fragment ||
    uri.query.length > 96
  )
    return;
  const query = new URLSearchParams(uri.query);
  const readSid = (key: string) => {
    const value = query.get(key);
    return value && /^[1-9]\d{0,6}$/.test(value) && Number(value) <= 8_000_000
      ? Number(value)
      : undefined;
  };
  const sid = readSid('sid');
  if (!sid || query.size !== 2) return;
  const to = readSid('to');
  if (to || query.get('mode') === 'impact') return { sid, to };
}
