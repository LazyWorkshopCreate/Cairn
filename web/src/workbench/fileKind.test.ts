import { describe, expect, it, vi } from 'vitest'
import {
  FILE_KIND,
  canEditAssetMetadata,
  canHaveChildNodes,
  canonicalDeepLinkPath,
  isTextNodeKind,
  readSelectedNodeSource,
} from './fileKind'

describe('fileKind helpers', () => {
  it('classifies text, child-bearing, and metadata-editable node kinds accurately', () => {
    expect(isTextNodeKind(FILE_KIND.MARKDOWN)).toBe(true)
    expect(isTextNodeKind(FILE_KIND.HTML)).toBe(true)
    expect(isTextNodeKind(FILE_KIND.FOLDER)).toBe(false)
    expect(isTextNodeKind(FILE_KIND.IMAGE)).toBe(false)
    expect(isTextNodeKind(FILE_KIND.ASSET)).toBe(false)

    expect(canHaveChildNodes(FILE_KIND.FOLDER)).toBe(true)
    expect(canHaveChildNodes(FILE_KIND.MARKDOWN)).toBe(true)
    expect(canHaveChildNodes(FILE_KIND.HTML)).toBe(true)
    expect(canHaveChildNodes(FILE_KIND.IMAGE)).toBe(false)
    expect(canHaveChildNodes(FILE_KIND.ASSET)).toBe(false)

    expect(canEditAssetMetadata(FILE_KIND.IMAGE)).toBe(true)
    expect(canEditAssetMetadata(FILE_KIND.ASSET)).toBe(true)
    expect(canEditAssetMetadata(FILE_KIND.MARKDOWN)).toBe(false)
    expect(canEditAssetMetadata(FILE_KIND.HTML)).toBe(false)
    expect(canEditAssetMetadata(FILE_KIND.FOLDER)).toBe(false)
  })

  it('uses HEAD without decoding body when selecting binary asset (kind=4) or image (kind=3)', async () => {
    for (const kind of [FILE_KIND.IMAGE, FILE_KIND.ASSET]) {
      const cancel = vi.fn().mockResolvedValue(undefined)
      const text = vi.fn().mockRejectedValue(new Error('should not decode binary body'))
      const fetcher = vi.fn().mockResolvedValue({
        ok: true,
        status: 200,
        headers: new Headers({ ETag: '"v3"' }),
        body: { cancel },
        text,
      } as unknown as Response)

      const result = await readSelectedNodeSource(
        { kind, path: '/assets/huge.pdf' },
        'ws-1',
        fetcher,
        (ws, path) => `/v1/workspaces/${ws}/files?path=${encodeURIComponent(path)}`,
      )

      expect(fetcher).toHaveBeenCalledWith(
        '/v1/workspaces/ws-1/files?path=%2Fassets%2Fhuge.pdf',
        { method: 'HEAD' },
      )
      expect(text).not.toHaveBeenCalled()
      expect(cancel).toHaveBeenCalledTimes(1)
      expect(result).toEqual({ etag: '"v3"', source: '' })
    }
  })

  it('uses GET and reads text for markdown and html nodes', async () => {
    const fetcher = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: new Headers({ ETag: '"v1"' }),
      text: vi.fn().mockResolvedValue('# Title'),
    } as unknown as Response)

    const result = await readSelectedNodeSource(
      { kind: FILE_KIND.MARKDOWN, path: '/doc.md' },
      'ws-1',
      fetcher,
      (ws, path) => `/v1/workspaces/${ws}/files?path=${encodeURIComponent(path)}`,
    )

    expect(fetcher).toHaveBeenCalledWith('/v1/workspaces/ws-1/files?path=%2Fdoc.md', undefined)
    expect(result).toEqual({ etag: '"v1"', source: '# Title' })
  })

  it('never binds a replacement node body or ETag to the deep-link node ID (SOL-R2-04)', async () => {
    const cancel = vi.fn().mockResolvedValue(undefined)
    const text = vi.fn().mockResolvedValue('# Replacement file')
    const fetcher = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: new Headers({ ETag: '"v-replacement"', 'X-Cairn-Node-Id': 'node-b' }),
      body: { cancel },
      text,
    } as unknown as Response)

    const result = await readSelectedNodeSource(
      { kind: FILE_KIND.MARKDOWN, path: 'docs/note.md' },
      'ws-1',
      fetcher,
      (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
      'node-a',
    )

    expect(result.nodeIdMismatch).toBe(true)
    expect(result.source).toBe('')
    expect(text).not.toHaveBeenCalled()
    expect(cancel).toHaveBeenCalledTimes(1)
  })

  it('rejects a response without any node identity when a deep-link node is expected (SOL-R3-04)', async () => {
    const cancel = vi.fn().mockResolvedValue(undefined)
    const text = vi.fn().mockResolvedValue('# Cached file from another node')
    const fetcher = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: new Headers({ ETag: '"v-cached"' }),
      body: { cancel },
      text,
    } as unknown as Response)

    const result = await readSelectedNodeSource(
      { kind: FILE_KIND.MARKDOWN, path: 'docs/note.md' },
      'ws-1',
      fetcher,
      (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
      'node-a',
    )

    expect(result.nodeIdMismatch).toBe(true)
    expect(result.source).toBe('')
    expect(text).not.toHaveBeenCalled()
    expect(cancel).toHaveBeenCalledTimes(1)
  })

  it('retries through the network-only transport for both GET and HEAD (SOL-R3-04)', async () => {
    for (const kind of [FILE_KIND.MARKDOWN, FILE_KIND.IMAGE]) {
      const fetcher = vi.fn().mockResolvedValue({
        ok: true,
        status: 200,
        headers: new Headers({ ETag: '"v-net"', 'X-Cairn-Node-Id': 'node-a' }),
        text: vi.fn().mockResolvedValue('# authoritative'),
        body: { cancel: vi.fn().mockResolvedValue(undefined) },
      } as unknown as Response)

      const result = await readSelectedNodeSource(
        { kind, path: 'docs/note.md' },
        'ws-1',
        fetcher,
        (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
        'node-a',
        { networkOnly: true },
      )

      expect(fetcher).toHaveBeenCalledWith(
        '/v1/workspaces/ws-1/files/docs/note.md',
        kind === FILE_KIND.MARKDOWN
          ? { networkOnly: true }
          : { method: 'HEAD', networkOnly: true },
      )
      expect(result.nodeIdMismatch).toBeUndefined()
    }
  })

  it('accepts the body when the response node ID matches the deep-link node', async () => {
    const fetcher = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: new Headers({ ETag: '"v-a"', 'X-Cairn-Node-Id': 'node-a' }),
      text: vi.fn().mockResolvedValue('# Intended file'),
    } as unknown as Response)

    const result = await readSelectedNodeSource(
      { kind: FILE_KIND.MARKDOWN, path: 'docs/note.md' },
      'ws-1',
      fetcher,
      (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
      'node-a',
    )

    expect(result).toEqual({ etag: '"v-a"', source: '# Intended file' })
  })
})

describe('deep-link canonical path (SOL-R2-04)', () => {
  it('uses the canonical path from GetNode even after the old path was reused', () => {
    // The stale URL hint was docs/note.md; node A moved to archive/note.md and B took the old path.
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.MARKDOWN, path: 'archive/note.md' }))
      .toBe('archive/note.md')
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.HTML, path: 'a/b/page.html' })).toBe('a/b/page.html')
  })

  it('falls back to an authoritative resolve only when an older payload omits path', () => {
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.MARKDOWN })).toBeNull()
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.MARKDOWN, path: '   ' })).toBeNull()
  })

  it('treats a folder deep link as the workspace root-relative empty path', () => {
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.FOLDER, path: '' })).toBe('')
    expect(canonicalDeepLinkPath({ kind: FILE_KIND.FOLDER })).toBe('')
  })
})
