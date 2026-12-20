import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  collapseRapidRevisions,
  compareRevisions,
  defaultDuplicateName,
  duplicateRevision,
  formatBytes,
  formatDeltaBytes,
  formatSourceKind,
  historicalPreviewUrl,
  listRevisions,
  restoreRevision,
  revisionContentUrl,
  RevisionActionError,
  type RevisionItem,
} from './revisions'

function makeRev(overrides: Partial<RevisionItem> = {}): RevisionItem {
  return {
    id: overrides.id ?? 'rev-1',
    revisionNumber: overrides.revisionNumber ?? 1,
    parentRevisionId: overrides.parentRevisionId ?? null,
    restoredFromRevisionId: overrides.restoredFromRevisionId ?? null,
    restoredFromRevisionNumber: overrides.restoredFromRevisionNumber ?? null,
    authorUserId: overrides.authorUserId ?? 'user-1',
    authorDisplayName: overrides.authorDisplayName ?? 'Alice',
    sourceKind: overrides.sourceKind ?? 'web',
    sourceClientId: overrides.sourceClientId ?? null,
    note: overrides.note ?? null,
    contentType: overrides.contentType ?? 'text/markdown',
    length: overrides.length ?? 120,
    sha256: overrides.sha256 ?? 'abc',
    createdAt: overrides.createdAt ?? '2026-11-14T10:00:00Z',
    isCurrent: overrides.isCurrent ?? false,
  }
}

describe('revisions helpers and API contracts', () => {
  const originalFetch = globalThis.fetch

  afterEach(() => {
    globalThis.fetch = originalFetch
  })

  it('collapses same-author same-client edits within 10 minutes while preserving head, notes, milestones, and pinned ids', () => {
    const items: RevisionItem[] = [
      makeRev({ id: 'r6', revisionNumber: 6, createdAt: '2026-11-14T10:30:00Z', isCurrent: true }),
      makeRev({ id: 'r5', revisionNumber: 5, createdAt: '2026-11-14T10:25:00Z' }),
      makeRev({ id: 'r4', revisionNumber: 4, createdAt: '2026-11-14T10:21:00Z' }),
      makeRev({ id: 'r3', revisionNumber: 3, createdAt: '2026-11-14T10:18:00Z', note: '关键里程碑' }),
      makeRev({ id: 'r2', revisionNumber: 2, createdAt: '2026-11-14T10:16:00Z', sourceKind: 'restore' }),
      makeRev({ id: 'r1', revisionNumber: 1, createdAt: '2026-11-14T09:50:00Z', authorUserId: 'user-2' }),
    ]

    const groups = collapseRapidRevisions(items)
    expect(groups.map(g => g.primary.id)).toEqual(['r6', 'r5', 'r3', 'r2', 'r1'])
    expect(groups[0].collapsed).toHaveLength(0)
    expect(groups[1].collapsed.map(i => i.id)).toEqual(['r4'])

    const withPinned = collapseRapidRevisions(items, new Set(['r4']))
    expect(withPinned.map(g => g.primary.id)).toEqual(['r6', 'r5', 'r4', 'r3', 'r2', 'r1'])
  })

  it('builds historical preview and download URLs cleanly', () => {
    expect(historicalPreviewUrl('ws 1', 'node/2', 'rev-9', 'dark', true)).toBe(
      '/v1/workspaces/ws%201/files/nodes/node%2F2/preview?revisionId=rev-9&theme=dark&wide=true',
    )
    expect(revisionContentUrl('ws-1', 'rev-9')).toBe('/v1/workspaces/ws-1/revisions/rev-9/content')
    expect(revisionContentUrl('ws-1', 'rev-9', true)).toBe('/v1/workspaces/ws-1/revisions/rev-9/content?download=1')
    expect(defaultDuplicateName('架构.md', 4)).toBe('架构 (v4 副本).md')
    expect(defaultDuplicateName('README', 2)).toBe('README (v2 副本)')
    expect(formatSourceKind('restore')).toBe('恢复')
    expect(formatBytes(2048)).toBe('2.0 KiB')
    expect(formatDeltaBytes(-512)).toBe('-512 B')
    expect(formatDeltaBytes(512)).toBe('+512 B')
  })

  it('lists paginated revisions and maps 412 / 422 / 429 API error contracts', async () => {
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/v1/auth/csrf') {
        return new Response(JSON.stringify({ token: 'csrf-1' }), { status: 200 })
      }
      if (url.includes('/revisions?')) {
        return new Response(JSON.stringify({
          nodeId: 'n1',
          name: 'doc.md',
          kind: 1,
          currentRevisionId: 'r2',
          currentRevisionNumber: 2,
          totalCount: 2,
          hasMore: true,
          nextBeforeRevisionNumber: 2,
          items: [makeRev({ id: 'r2', revisionNumber: 2, isCurrent: true })],
        }), { status: 200 })
      }
      if (url.includes('/compare?')) {
        return new Response(null, { status: 429 })
      }
      if (url.endsWith('/restore')) {
        return new Response(JSON.stringify({ error: 'revision_conflict', currentRevisionId: 'r99' }), { status: 412 })
      }
      if (url.endsWith('/duplicate')) {
        return new Response(JSON.stringify({ error: 'extension_conflict' }), { status: 422 })
      }
      throw new Error(`unexpected ${url}`)
    }) as typeof fetch

    const page = await listRevisions('w1', 'n1', { limit: 10, beforeRevisionNumber: 5 })
    expect(page.currentRevisionNumber).toBe(2)
    expect(page.hasMore).toBe(true)

    await expect(compareRevisions('w1', 'n1', 'r1', 'r2')).rejects.toMatchObject({
      status: 429,
      code: 'rate_limited',
    })

    await expect(restoreRevision('w1', 'n1', 'r1', '"r2"')).rejects.toMatchObject({
      status: 412,
      code: 'revision_conflict',
      currentRevisionId: 'r99',
    })

    await expect(duplicateRevision('w1', 'n1', 'r1', { name: 'bad.txt' })).rejects.toBeInstanceOf(RevisionActionError)
  })
})
