import { beforeEach, describe, expect, it, vi } from 'vitest'

const sessionMocks = vi.hoisted(() => ({
  unsyncedSummary: vi.fn(),
  exportAllUnsyncedDrafts: vi.fn()
}))

vi.mock('./session', () => sessionMocks)

import { useUnsyncedGuard } from './unsyncedGuard'

describe('useUnsyncedGuard 3-option flow', () => {
  beforeEach(() => {
    sessionMocks.unsyncedSummary.mockReset()
    sessionMocks.exportAllUnsyncedDrafts.mockReset()
  })

  it('destroys immediately when no unsynced items exist', async () => {
    sessionMocks.unsyncedSummary.mockResolvedValue({
      summaryVersion: 3,
      pendingOps: 0,
      conflicts: 0,
      hasUnsynced: false,
      workspaces: []
    })
    const destroy = vi.fn().mockResolvedValue(undefined)
    const guard = useUnsyncedGuard()

    const done = await guard.start(destroy)
    expect(done).toBe(true)
    expect(guard.open.value).toBe(false)
    expect(destroy).toHaveBeenCalledWith(3)
  })

  it('opens 3-option modal when unsynced items exist and supports export-then-destroy and discard', async () => {
    sessionMocks.unsyncedSummary.mockResolvedValue({
      summaryVersion: 7,
      pendingOps: 2,
      conflicts: 1,
      hasUnsynced: true,
      workspaces: [{ workspaceId: 'ws-1', workspaceName: '个人', pendingOps: 2, conflicts: 1 }]
    })
    sessionMocks.exportAllUnsyncedDrafts.mockResolvedValue(2)
    const destroy = vi.fn().mockResolvedValue(undefined)
    const guard = useUnsyncedGuard()

    const pendingPromise = guard.start(destroy)
    await vi.waitFor(() => expect(guard.open.value).toBe(true))
    expect(destroy).not.toHaveBeenCalled()

    await guard.exportAndContinue()
    expect(await pendingPromise).toBe(true)
    expect(sessionMocks.exportAllUnsyncedDrafts).toHaveBeenCalledTimes(1)
    expect(destroy).toHaveBeenCalledWith(7)
    expect(guard.open.value).toBe(false)
  })

  it('refreshes summary and stays open if confirmed version went stale before destroy', async () => {
    sessionMocks.unsyncedSummary
      .mockResolvedValueOnce({
        summaryVersion: 7,
        pendingOps: 1,
        conflicts: 0,
        hasUnsynced: true,
        workspaces: []
      })
      .mockResolvedValueOnce({
        summaryVersion: 8,
        pendingOps: 2,
        conflicts: 0,
        hasUnsynced: true,
        workspaces: []
      })
    const destroy = vi
      .fn()
      .mockRejectedValueOnce('冲突：未同步修改摘要已更新，请重新确认后再继续（summary=8）。')
      .mockResolvedValueOnce(undefined)
    const guard = useUnsyncedGuard()

    const pendingPromise = guard.start(destroy)
    await vi.waitFor(() => expect(guard.open.value).toBe(true))

    await guard.discardAndContinue()
    expect(guard.open.value).toBe(true)
    expect(guard.summary.value?.summaryVersion).toBe(8)
    expect(guard.error.value).toContain('刷新统计')

    await guard.discardAndContinue()
    expect(await pendingPromise).toBe(true)
    expect(destroy).toHaveBeenNthCalledWith(2, 8)
  })

  it('aborts cleanly on cancel without exporting or destroying', async () => {
    sessionMocks.unsyncedSummary.mockResolvedValue({
      summaryVersion: 4,
      pendingOps: 1,
      conflicts: 0,
      hasUnsynced: true,
      workspaces: []
    })
    const destroy = vi.fn()
    const guard = useUnsyncedGuard()

    const pendingPromise = guard.start(destroy)
    await vi.waitFor(() => expect(guard.open.value).toBe(true))
    guard.cancel()

    expect(await pendingPromise).toBe(false)
    expect(destroy).not.toHaveBeenCalled()
    expect(sessionMocks.exportAllUnsyncedDrafts).not.toHaveBeenCalled()
  })
  it.each([0, new Error('草稿导出不完整：无法读取草稿内容。')])(
    'keeps reset blocked until a separate discard after incomplete export (%s)', async result => {
      sessionMocks.unsyncedSummary.mockResolvedValue({
        summaryVersion: 9, pendingOps: 0, conflicts: 0, editorBuffers: 1, hasUnsynced: true, workspaces: []
      })
      if (result instanceof Error) sessionMocks.exportAllUnsyncedDrafts.mockRejectedValue(result)
      else sessionMocks.exportAllUnsyncedDrafts.mockResolvedValue(result)
      const destroy = vi.fn().mockResolvedValue(undefined)
      const guard = useUnsyncedGuard()
      const pending = guard.start(destroy)
      await vi.waitFor(() => expect(guard.open.value).toBe(true))
      await guard.exportAndContinue()
      expect(guard.error.value).toContain('草稿导出不完整')
      expect(destroy).not.toHaveBeenCalled()
      expect(guard.open.value).toBe(true)
      await guard.discardAndContinue()
      expect(await pending).toBe(true)
      expect(destroy).toHaveBeenCalledExactlyOnceWith(9)
    },
  )

})
