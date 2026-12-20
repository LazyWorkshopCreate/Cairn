import { createApp, h, nextTick, ref, type App as VueApp } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { FileNode } from '../api'

const tauriMocks = vi.hoisted(() => ({
  invoke: vi.fn(),
  isDesktop: true,
}))

vi.mock('@tauri-apps/api/core', () => ({
  invoke: tauriMocks.invoke,
}))

vi.mock('../platform', () => ({
  isDesktopShell: () => tauriMocks.isDesktop,
  assetOrigin: () => '',
}))

import ConflictDiffDialog from '../ConflictDiffDialog.vue'
import HistoryDrawer from '../HistoryDrawer.vue'
import {
  defaultConflictCopyName,
  readConflictContents,
  resolveConflict,
} from './conflicts'

async function flushUi(rounds = 6) {
  for (let i = 0; i < rounds; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

describe('Desktop offline history & 3-way conflict diff (V4)', () => {
  let activeApp: VueApp<Element> | null = null
  let host: HTMLElement | null = null
  const origTauri = (window as Window & { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__

  beforeEach(() => {
    tauriMocks.isDesktop = true
    ;(window as Window & { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__ = { mock: true }
    tauriMocks.invoke.mockReset()
  })

  afterEach(() => {
    activeApp?.unmount()
    activeApp = null
    host?.remove()
    host = null
    ;(window as Window & { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__ = origTauri
  })

  function mountComponent(renderFn: () => ReturnType<typeof h>) {
    host = document.createElement('div')
    document.body.appendChild(host)
    activeApp = createApp({ render: renderFn })
    activeApp.mount(host)
  }

  it('derives kind-safe copy names and invokes read_conflict_contents (VH-18)', async () => {
    expect(defaultConflictCopyName('spec.html', '12345678-aaaa')).toBe('spec-冲突副本-12345678.html')
    expect(defaultConflictCopyName('note.md', '12345678-aaaa')).toBe('note-冲突副本-12345678.md')
    expect(defaultConflictCopyName(null, 'abcdef123456')).toBe('冲突副本-abcdef12.md')

    tauriMocks.invoke.mockResolvedValueOnce({
      conflictId: 'c1',
      nodeId: 'n1',
      fileName: 'spec.md',
      kind: 1,
      conflictKind: 'content',
      baseRevisionId: 'r0',
      localSha256: 'abc',
      serverRevisionId: 'r2',
      baseText: 'line1',
      localText: 'line1 local',
      serverText: 'line1 server',
    })

    const res = await readConflictContents('ws-1', 'c1')
    expect(tauriMocks.invoke).toHaveBeenCalledWith('read_conflict_contents', {
      workspaceId: 'ws-1',
      conflictId: 'c1',
    })
    expect(res.baseText).toBe('line1')
    expect(res.serverText).toBe('line1 server')
  })

  it('shows 3-way tabs and save-copy action in ConflictDiffDialog for Desktop conflicts (VH-18)', async () => {
    const saveCopySpy = vi.fn()
    const reloadSpy = vi.fn()
    const overwriteSpy = vi.fn()

    mountComponent(() =>
      h(ConflictDiffDialog, {
        open: true,
        fileName: 'design.md',
        baseContent: 'baseline',
        localContent: 'local edit',
        serverContent: 'server edit',
        baseLabel: '共同基线',
        serverLabel: '服务器版本',
        localLabel: '本地冲突版本',
        allowSaveCopy: true,
        defaultTargetName: 'design-冲突副本-12345678.md',
        closeLabel: '暂不处理',
        reloadLabel: '保留服务器版本',
        saveCopyLabel: '另存为副本',
        overwriteLabel: '覆盖为本地版本',
        onSaveCopy: saveCopySpy,
        onReloadServer: reloadSpy,
        onOverwriteLocal: overwriteSpy,
      }),
    )

    await flushUi(10)
    const dialog = document.body.querySelector('.el-dialog')!
    expect(dialog).not.toBeNull()
    const tabs = dialog.querySelectorAll('.conflict-tab-btn')
    expect(tabs.length).toBe(3)
    expect(dialog.textContent).toContain('本地冲突版本 vs 服务器版本')
    expect(dialog.textContent).toContain('共同基线 vs 本地冲突版本')

    const copyBtn = Array.from(dialog.querySelectorAll('button')).find(b => b.textContent?.trim() === '另存为副本')!
    copyBtn.click()
    await flushUi()
    expect(saveCopySpy).toHaveBeenCalledOnce()
  })

  it('submits an editable custom target filename for save-copy and name-taken overwrite (SOL-R1-11)', async () => {
    const saveCopySpy = vi.fn()
    const overwriteSpy = vi.fn()

    mountComponent(() =>
      h(ConflictDiffDialog, {
        open: true,
        fileName: 'note.md',
        baseContent: 'baseline',
        localContent: 'local edit',
        serverContent: 'server edit',
        allowSaveCopy: true,
        defaultTargetName: 'note-冲突副本-12345678.md',
        onSaveCopy: saveCopySpy,
        onOverwriteLocal: overwriteSpy,
      }),
    )

    await flushUi(10)
    const dialog = document.body.querySelector('.el-dialog')!
    const input = dialog.querySelector<HTMLInputElement>('#conflict-target-name')!
    expect(input).not.toBeNull()
    expect(input.value).toBe('note-冲突副本-12345678.md')

    input.value = '自定义副本.html'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flushUi()

    const copyBtn = Array.from(dialog.querySelectorAll('button'))
      .find(button => button.textContent?.trim() === '另存为本地副本')!
    copyBtn.click()
    await flushUi()
    expect(saveCopySpy).toHaveBeenCalledWith('自定义副本.html', null)

    const overwriteBtn = Array.from(dialog.querySelectorAll('button'))
      .find(button => button.textContent?.trim() === '保留我的修改并覆盖保存')!
    overwriteBtn.click()
    await flushUi()
    expect(overwriteSpy).toHaveBeenCalledWith('自定义副本.html')

    // 清空文件名后两个动作都不可提交，避免把空名字发给后端。
    input.value = '   '
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flushUi()
    expect(copyBtn.disabled).toBe(true)
    expect(overwriteBtn.disabled).toBe(true)
  })

  it('loads cached snapshots in Desktop offline mode with disabled restore/duplicate controls (VH-19)', async () => {
    const node = ref<FileNode>({
      id: 'node-doc',
      parentId: 'root',
      name: 'guide.md',
      path: 'guide.md',
      kind: 1,
      description: '',
      tags: [],
      treeVersion: 2,
      currentRevisionId: 'rev-local',
      isLeaf: true,
    })

    tauriMocks.invoke.mockImplementation(async (cmd: string, args: Record<string, string>) => {
      if (cmd === 'list_cached_revisions') {
        return [
          {
            id: 'rev-local',
            nodeId: 'node-doc',
            workspaceId: 'ws-1',
            sha256: 'hash2222aaaa',
            length: 12,
            contentType: 'text/markdown',
            createdAt: '2026-11-14T12:00:00Z',
            source: 'local',
            isCurrent: true,
            blobCached: true,
          },
          {
            id: 'rev-srv',
            nodeId: 'node-doc',
            workspaceId: 'ws-1',
            sha256: 'hash1111bbbb',
            length: 10,
            contentType: 'text/markdown',
            createdAt: '2026-11-14T10:00:00Z',
            source: 'server',
            isCurrent: false,
            blobCached: true,
          },
        ]
      }
      if (cmd === 'read_cached_revision_text') {
        return args.revisionId === 'rev-local' ? '# New' : '# Old'
      }
      throw new Error(`unexpected cmd ${cmd}`)
    })

    mountComponent(() =>
      h(HistoryDrawer, {
        open: true,
        workspaceId: 'ws-1',
        node: node.value,
        currentTag: '"rev-local"',
        canWrite: true,
        offline: true,
      }),
    )

    await flushUi(10)
    const drawer = document.body.querySelector('.history-drawer')!
    expect(drawer.textContent).toContain('离线快照模式（部分能力需联网）')
    expect(drawer.textContent).toContain('本机离线草稿')
    expect(drawer.textContent).toContain('离线缓存快照')

    const restoreBtns = Array.from(
      drawer.querySelectorAll('button[aria-label="恢复此版"]'),
    ) as HTMLButtonElement[]
    expect(restoreBtns.length).toBeGreaterThan(0)
    expect(restoreBtns.every(btn => btn.disabled)).toBe(true)

    const diffHost = drawer.querySelector('.text-diff-viewer')
    expect(diffHost).toBeTruthy()
    expect(tauriMocks.invoke).toHaveBeenCalledWith('read_cached_revision_text', {
      workspaceId: 'ws-1',
      revisionId: 'rev-local',
    })
  })

  it('requires and forwards the real root node ID when the original parent is gone (SOL-R3-12)', async () => {
    const saveCopySpy = vi.fn()
    tauriMocks.invoke.mockResolvedValue(null)
    const rootId = '5f1f2a3b-0000-4000-8000-000000000001'
    mountComponent(() =>
      h(ConflictDiffDialog, {
        open: true,
        fileName: 'note.md',
        localContent: 'local edit',
        serverContent: 'server edit',
        allowSaveCopy: true,
        defaultTargetName: 'note-冲突副本-12345678.md',
        destinations: [
          { nodeId: rootId, name: '工作空间根目录' },
          { nodeId: 'folder-2', name: '归档' },
        ],
        destinationRequired: true,
        defaultDestinationId: rootId,
        onSaveCopy: (name: string, parentId: string | null) => {
          saveCopySpy(name, parentId)
          void resolveConflict('c1', 'save_copy', 'ws-1', name, parentId)
        },
      }),
    )

    await flushUi(10)
    const dialog = document.body.querySelector('.el-dialog')!
    expect(dialog.textContent).toContain('原所在文件夹已被删除或不可写')
    const select = dialog.querySelector<HTMLSelectElement>('#conflict-destination')!
    expect(select).not.toBeNull()
    // parentAvailable=false 时默认落到携带真实根 ID 的根目录选项。
    expect(select.value).toBe(rootId)
    select.value = rootId
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await flushUi()

    const copyBtn = Array.from(dialog.querySelectorAll('button'))
      .find(button => button.textContent?.trim() === '另存为本地副本')!
    copyBtn.click()
    await flushUi()
    expect(saveCopySpy).toHaveBeenCalledWith('note-冲突副本-12345678.md', rootId)
    expect(tauriMocks.invoke).toHaveBeenCalledWith('resolve_conflict', {
      id: 'c1',
      action: 'save_copy',
      workspaceId: 'ws-1',
      copyName: 'note-冲突副本-12345678.md',
      parentId: rootId,
    })
  })

  it('passes an explicit destination parent to resolve_conflict (SOL-R2-09)', async () => {
    tauriMocks.invoke.mockResolvedValueOnce(null)
    await resolveConflict('c1', 'save_copy', 'ws-1', 'copy.md', 'folder-2')
    expect(tauriMocks.invoke).toHaveBeenCalledWith('resolve_conflict', {
      id: 'c1',
      action: 'save_copy',
      workspaceId: 'ws-1',
      copyName: 'copy.md',
      parentId: 'folder-2',
    })
    await resolveConflict('c1', 'save_copy', 'ws-1', 'copy.md')
    expect(tauriMocks.invoke).toHaveBeenLastCalledWith('resolve_conflict', {
      id: 'c1',
      action: 'save_copy',
      workspaceId: 'ws-1',
      copyName: 'copy.md',
      parentId: null,
    })
  })
})
