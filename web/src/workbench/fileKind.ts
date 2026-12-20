export const FILE_KIND = {
  FOLDER: 0,
  MARKDOWN: 1,
  HTML: 2,
  IMAGE: 3,
  ASSET: 4,
} as const

export function isTextNodeKind(kind: number | null | undefined): boolean {
  return kind === FILE_KIND.MARKDOWN || kind === FILE_KIND.HTML
}

export function canHaveChildNodes(kind: number | null | undefined): boolean {
  return kind !== FILE_KIND.IMAGE && kind !== FILE_KIND.ASSET
}

export function canEditAssetMetadata(kind: number | null | undefined): boolean {
  return kind === FILE_KIND.IMAGE || kind === FILE_KIND.ASSET
}

/**
 * Picks the authorized canonical path from a `GetNode` payload. Deep links must never reuse a
 * hinted or cached `route.query.path`: after the intended node moved and its old path was reused,
 * that hint resolves to a different file. `null` means the payload predates the canonical `path`
 * field and the caller has to resolve authoritatively by node ID (SOL-R2-04).
 */
export function canonicalDeepLinkPath(
  detail: { kind: number; path?: string | null },
): string | null {
  if (detail.kind === FILE_KIND.FOLDER) return ''
  const path = detail.path?.trim()
  return path ? path : null
}

export interface SelectedNodeSource {
  etag: string
  source: string
  previewOnly?: boolean
  /** Set when the response carries a different node ID than the one being opened. */
  nodeIdMismatch?: boolean
}

export interface SelectedNodeSourceOptions {
  /** Desktop: bypass cached/pending reads and answer from the server only. */
  networkOnly?: boolean
}

export async function readSelectedNodeSource(
  node: { kind: number; path: string },
  workspaceId: string,
  fetcher: (path: string, init?: RequestInit & { networkOnly?: boolean }) => Promise<Response>,
  urlFor: (workspaceId: string, path: string) => string,
  expectedNodeId?: string,
  options?: SelectedNodeSourceOptions,
): Promise<SelectedNodeSource> {
  const isText = isTextNodeKind(node.kind)
  const init: (RequestInit & { networkOnly?: boolean }) | undefined = isText
    ? (options?.networkOnly ? { networkOnly: true } : undefined)
    : { method: 'HEAD', ...(options?.networkOnly ? { networkOnly: true } : {}) }
  const response = await fetcher(urlFor(workspaceId, node.path), init)
  const etag = response.headers.get('ETag') ?? ''
  const previewOnly = response.status === 403
    && response.headers.get('X-Cairn-Preview-Only') === '1'
  const resolvedNodeId = response.headers.get('X-Cairn-Node-Id')
  // The server (and the desktop cache) stamp the resolved node identity on file responses. When the
  // caller supplies the intended node ID, a successful response must prove it belongs to that node:
  // a missing identity is just as unsafe as a different one, because the desktop can serve another
  // node's pending revision at a reused path. Never bind that body or ETag (SOL-R3-04).
  if (expectedNodeId && (response.ok || previewOnly)
    && resolvedNodeId !== expectedNodeId) {
    await response.body?.cancel()
    return { etag, source: '', nodeIdMismatch: true }
  }
  if (previewOnly) {
    await response.body?.cancel()
    return { etag, source: '', previewOnly: true }
  }
  if (!response.ok) throw new Error(`无法读取文件（${response.status}）`)
  if (!isText) {
    await response.body?.cancel()
    return { etag, source: '' }
  }
  return { etag, source: await response.text() }
}
