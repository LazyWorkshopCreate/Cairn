import { describe, expect, it, vi } from 'vitest'
import {
  computeDropPosition,
  computeSiblingReorderBeforeId,
  isInvalidMoveTarget,
  moveNodePosition,
} from './treeMove'

describe('workbench treeMove', () => {
  it('computes beforeId accurately for moveUp and moveDown across sibling positions', () => {
    const siblings = [{ id: 'a' }, { id: 'b' }, { id: 'c' }, { id: 'd' }]

    expect(computeSiblingReorderBeforeId(siblings, 'a', 'up')).toEqual({ ok: false, beforeId: null })
    expect(computeSiblingReorderBeforeId(siblings, 'b', 'up')).toEqual({ ok: true, beforeId: 'a' })
    expect(computeSiblingReorderBeforeId(siblings, 'd', 'up')).toEqual({ ok: true, beforeId: 'c' })

    expect(computeSiblingReorderBeforeId(siblings, 'a', 'down')).toEqual({ ok: true, beforeId: 'c' })
    expect(computeSiblingReorderBeforeId(siblings, 'b', 'down')).toEqual({ ok: true, beforeId: 'd' })
    expect(computeSiblingReorderBeforeId(siblings, 'c', 'down')).toEqual({ ok: true, beforeId: null })
    expect(computeSiblingReorderBeforeId(siblings, 'd', 'down')).toEqual({ ok: false, beforeId: null })

    expect(computeSiblingReorderBeforeId([{ id: 'only' }], 'only', 'up')).toEqual({ ok: false, beforeId: null })
    expect(computeSiblingReorderBeforeId([{ id: 'only' }], 'only', 'down')).toEqual({ ok: false, beforeId: null })
    expect(computeSiblingReorderBeforeId(siblings, 'missing', 'down')).toEqual({ ok: false, beforeId: null })
  })

  it('rejects self, descendant paths, and non-container nodes as move targets', () => {
    const folder = { id: 'dir-1', path: '设计/规范' }

    expect(isInvalidMoveTarget(folder, { id: 'dir-1', path: '设计/规范', kind: 0 })).toBe(true)
    expect(isInvalidMoveTarget(folder, { id: 'dir-2', path: '设计/规范/子目录', kind: 0 })).toBe(true)
    expect(isInvalidMoveTarget(folder, { id: 'doc-1', path: '设计/规范/概述.md', kind: 1 })).toBe(true)
    expect(isInvalidMoveTarget(folder, { id: 'img-1', path: '设计/logo.png', kind: 3 })).toBe(true)
    expect(isInvalidMoveTarget(folder, { id: 'pdf-1', path: '设计/手册.pdf', kind: 4 })).toBe(true)

    // 前缀相同但并非子目录的兄弟目录应允许选入
    expect(isInvalidMoveTarget(folder, { id: 'dir-3', path: '设计/规范v2', kind: 0 })).toBe(false)
    expect(isInvalidMoveTarget(folder, { id: 'root', path: '', kind: 0 })).toBe(false)
    expect(isInvalidMoveTarget(folder, { id: 'doc-2', path: '设计/汇总.md', kind: 1 })).toBe(false)
  })

  it('computes desktop drag-drop position consistently with sibling reorder semantics', () => {
    const siblings = [{ id: 'a' }, { id: 'b' }, { id: 'c' }]
    expect(computeDropPosition(
      { id: 'c' },
      { id: 'a', path: '目录/A.md', parentId: 'dir-1' },
      'before',
      siblings,
      'root-1',
    )).toEqual({ parentId: 'dir-1', parentPath: '目录', beforeId: 'a' })

    expect(computeDropPosition(
      { id: 'a' },
      { id: 'b', path: '目录/B.md', parentId: 'dir-1' },
      'after',
      siblings,
      'root-1',
    )).toEqual({ parentId: 'dir-1', parentPath: '目录', beforeId: 'c' })

    expect(computeDropPosition(
      { id: 'a' },
      { id: 'dir-2', path: '目标目录', parentId: null },
      'inner',
      [],
      'root-1',
    )).toEqual({ parentId: 'dir-2', parentPath: '目标目录', beforeId: null })
  })

  it('calls PATCH .../position with If-Match and maps conflict errors clearly', async () => {
    const fetcher = vi.fn().mockResolvedValueOnce(
      new Response(JSON.stringify({ id: 'n1', treeVersion: 9, referencesMayBreak: true }), { status: 200 }),
    )
    const result = await moveNodePosition({
      fetcher,
      workspaceId: 'ws-1',
      node: { id: 'n1', treeVersion: 8 },
      parentId: 'dir-2',
      beforeId: null,
    })
    expect(result).toEqual({ treeVersion: 9, referencesMayBreak: true })
    expect(fetcher).toHaveBeenCalledWith(
      '/v1/workspaces/ws-1/files/nodes/n1/position',
      expect.objectContaining({
        method: 'PATCH',
        headers: expect.objectContaining({ 'If-Match': '"v8"' }),
        body: JSON.stringify({ parentId: 'dir-2', beforeId: null }),
      }),
    )

    const conflictFetcher = vi.fn().mockResolvedValueOnce(new Response('', { status: 409 }))
    await expect(moveNodePosition({
      fetcher: conflictFetcher,
      workspaceId: 'ws-1',
      node: { id: 'n1', treeVersion: 8 },
      parentId: 'dir-2',
      beforeId: null,
    })).rejects.toThrow('同名')
  })
})
