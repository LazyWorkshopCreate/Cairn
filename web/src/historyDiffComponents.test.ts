import { createApp, h, nextTick, ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import TextDiffViewer from './TextDiffViewer.vue'
import RenderedDiffViewer from './RenderedDiffViewer.vue'
import ImageDiffViewer from './ImageDiffViewer.vue'
import ConflictDiffDialog from './ConflictDiffDialog.vue'
import DiscussionPanel from './DiscussionPanel.vue'
import HistoryDrawer from './HistoryDrawer.vue'
import type { FileNode } from './api'

async function flushUi(rounds = 6): Promise<void> {
  for (let i = 0; i < rounds; i++) {
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}

describe('Version history & diff components (V3)', () => {
  const originalFetch = globalThis.fetch
  const originalCreateObjectUrl = URL.createObjectURL
  const originalRevokeObjectUrl = URL.revokeObjectURL
  const cleanups: Array<() => void> = []

  afterEach(() => {
    for (const cleanup of cleanups.splice(0)) cleanup()
    globalThis.fetch = originalFetch
    URL.createObjectURL = originalCreateObjectUrl
    URL.revokeObjectURL = originalRevokeObjectUrl
  })

  function mountComponent(renderFn: () => ReturnType<typeof h>): HTMLElement {
    const host = document.createElement('div')
    document.body.append(host)
    const app = createApp({ render: renderFn })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })
    return host
  }

  it('mounts TextDiffViewer with CodeMirror MergeView and switches split/unified modes', async () => {
    const host = mountComponent(() =>
      h(TextDiffViewer, {
        baseText: '# Title\nline 1\nline 2\n',
        targetText: '# Title\nline 1 updated\nline 2\nadded line\n',
        baseLabel: 'v1',
        targetLabel: 'v2',
        language: 'markdown',
      }),
    )

    await flushUi(10)

    expect(host.querySelector('.cm-mergeView, .cm-editor')).not.toBeNull()
    expect(host.textContent).toContain('1 / 2')

    const toolbarBtns = Array.from(host.querySelectorAll<HTMLButtonElement>('.diff-toolbar .diff-icon-btn'))
    expect(toolbarBtns.length).toBe(6)
    for (const btn of toolbarBtns) {
      expect(btn.textContent?.trim()).toBe('')
      expect(btn.querySelector('svg')).not.toBeNull()
    }

    const inlineBtn = host.querySelector<HTMLButtonElement>('button[aria-label="行内"]')!
    inlineBtn.click()
    await flushUi(8)
    expect(host.querySelector('.cm-editor')).not.toBeNull()

    const fsBtn = host.querySelector<HTMLButtonElement>('button[aria-label="全屏查看"]')!
    fsBtn.click()
    await flushUi(2)
    expect(host.querySelector('.text-diff-viewer.is-fullscreen')).not.toBeNull()
    expect(fsBtn.getAttribute('aria-label')).toBe('退出全屏')

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushUi(2)
    expect(host.querySelector('.text-diff-viewer.is-fullscreen')).toBeNull()
  })

  it('renders RenderedDiffViewer strictly sandboxed without allow-scripts and toggles block diff outline (VH-12, VH-15)', async () => {
    const host = mountComponent(() =>
      h(RenderedDiffViewer, {
        workspaceId: 'ws-1',
        nodeId: 'node-1',
        nodeKind: 1,
        baseRevisionId: 'rev-1',
        baseNumber: 1,
        targetRevisionId: 'rev-2',
        targetNumber: 2,
        blockDiffs: [
          { changeType: 'modified', baseBlockKey: 'b1', targetBlockKey: 't1', label: '引言段落' },
          { changeType: 'added', baseBlockKey: null, targetBlockKey: 't2', label: '新增小结' },
        ],
      }),
    )

    await flushUi()

    const frames = Array.from(host.querySelectorAll('iframe'))
    expect(frames).toHaveLength(2)
    for (const frame of frames) {
      const sandbox = frame.getAttribute('sandbox') ?? ''
      expect(sandbox).toContain('allow-same-origin')
      expect(sandbox).not.toContain('allow-scripts')
    }

    const outlineToggle = host.querySelector<HTMLButtonElement>('button[aria-label="变更大纲 (2)"]')!
    expect(outlineToggle).not.toBeNull()
    expect(outlineToggle.textContent?.trim()).toBe('')
    expect(outlineToggle.querySelector('svg')).not.toBeNull()
    outlineToggle.click()
    await flushUi(3)

    expect(host.textContent).toContain('引言段落')
    expect(host.textContent).toContain('新增小结')

    const fsBtn = host.querySelector<HTMLButtonElement>('button[aria-label="全屏查看"]')!
    expect(fsBtn.textContent?.trim()).toBe('')
    fsBtn.click()
    await flushUi(2)
    expect(host.querySelector('.rendered-diff-viewer.is-fullscreen')).not.toBeNull()
    fsBtn.click()
    await flushUi(2)
    expect(host.querySelector('.rendered-diff-viewer.is-fullscreen')).toBeNull()
  })

  it('loads ImageDiffViewer via authenticated blob URLs and revokes them on unmount (VH-14)', async () => {
    const createdUrls: string[] = []
    const revokedUrls: string[] = []
    URL.createObjectURL = vi.fn(() => {
      const u = `blob:mock-${createdUrls.length + 1}`
      createdUrls.push(u)
      return u
    })
    URL.revokeObjectURL = vi.fn((u: string) => {
      revokedUrls.push(u)
    })
    globalThis.fetch = vi.fn(async () => new Response(new Blob(['png']), { status: 200 })) as typeof fetch

    const host = mountComponent(() =>
      h(ImageDiffViewer, {
        workspaceId: 'ws-1',
        baseRevisionId: 'rev-1',
        baseNumber: 1,
        baseLength: 1024,
        targetRevisionId: 'rev-2',
        targetNumber: 2,
        targetLength: 2048,
        alt: 'logo.png',
      }),
    )

    await flushUi()
    expect(createdUrls).toEqual(['blob:mock-1', 'blob:mock-2'])
    expect(host.textContent).toContain('v1')
    expect(host.textContent).toContain('v2')

    const imgBtns = Array.from(host.querySelectorAll<HTMLButtonElement>('.image-diff-toolbar .diff-icon-btn'))
    expect(imgBtns.length).toBe(4)
    for (const btn of imgBtns) {
      expect(btn.textContent?.trim()).toBe('')
      expect(btn.querySelector('svg')).not.toBeNull()
    }

    const swipeBtn = host.querySelector<HTMLButtonElement>('button[aria-label="卷帘对比"]')!
    swipeBtn.click()
    await flushUi(3)
    expect(host.querySelector('.image-swipe-stage')).not.toBeNull()

    const fsBtn = host.querySelector<HTMLButtonElement>('button[aria-label="全屏查看"]')!
    fsBtn.click()
    await flushUi(2)
    expect(host.querySelector('.image-diff-viewer.is-fullscreen')).not.toBeNull()
    fsBtn.click()
    await flushUi(2)
    expect(host.querySelector('.image-diff-viewer.is-fullscreen')).toBeNull()

    const cleanup = cleanups.pop()!
    cleanup()
    expect(revokedUrls).toEqual(['blob:mock-1', 'blob:mock-2'])
  })

  it('renders 2-way and 3-way tabs in ConflictDiffDialog (VH-20, VH-21)', async () => {
    const reloadSpy = vi.fn()
    const overwriteSpy = vi.fn()

    mountComponent(() =>
      h(ConflictDiffDialog, {
        open: true,
        fileName: 'guide.md',
        serverContent: '# Server\nline',
        localContent: '# Local\nline',
        baseContent: '# Base\nline',
        onReloadServer: reloadSpy,
        onOverwriteLocal: overwriteSpy,
      }),
    )

    await flushUi(10)
    const dialog = document.body.querySelector('.el-dialog')!
    expect(dialog).not.toBeNull()
    const tabs = Array.from(dialog.querySelectorAll('.conflict-tab-btn'))
    expect(tabs).toHaveLength(3)

    const reloadBtn = Array.from(dialog.querySelectorAll('button')).find(b =>
      b.textContent?.includes('使用服务器最新版本覆盖本地'),
    )!
    reloadBtn.click()
    expect(reloadSpy).toHaveBeenCalledOnce()

    const overwriteBtn = Array.from(dialog.querySelectorAll('button')).find(b =>
      b.textContent?.includes('保留我的修改并覆盖保存'),
    )!
    overwriteBtn.click()
    expect(overwriteSpy).toHaveBeenCalledOnce()
  })

  it('handles offline mode, binary fallback, pagination, and restore inside HistoryDrawer (VH-18, VH-23)', async () => {
    const node = ref<FileNode>({
      id: 'node-pptx',
      parentId: 'root',
      name: 'deck.pptx',
      path: 'deck.pptx',
      kind: 4,
      description: '',
      tags: [],
      treeVersion: 1,
      currentRevisionId: 'r2',
      isLeaf: true,
    })

    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/v1/auth/csrf') {
        return new Response(JSON.stringify({ token: 'csrf-1' }), { status: 200 })
      }
      if (url.includes('/revisions?')) {
        return new Response(JSON.stringify({
          nodeId: 'node-pptx',
          name: 'deck.pptx',
          kind: 4,
          currentRevisionId: 'r2',
          currentRevisionNumber: 2,
          totalCount: 3,
          hasMore: true,
          nextBeforeRevisionNumber: 2,
          items: [
            {
              id: 'r2',
              revisionNumber: 2,
              parentRevisionId: 'r1',
              restoredFromRevisionId: null,
              restoredFromRevisionNumber: null,
              authorUserId: 'u1',
              authorDisplayName: 'Alice',
              sourceKind: 'web',
              sourceClientId: null,
              note: null,
              contentType: 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
              length: 50000,
              sha256: 'bbb',
              createdAt: '2026-11-14T11:00:00Z',
              isCurrent: true,
            },
            {
              id: 'r1',
              revisionNumber: 1,
              parentRevisionId: null,
              restoredFromRevisionId: null,
              restoredFromRevisionNumber: null,
              authorUserId: 'u1',
              authorDisplayName: 'Alice',
              sourceKind: 'web',
              sourceClientId: null,
              note: null,
              contentType: 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
              length: 42000,
              sha256: 'aaa',
              createdAt: '2026-11-14T09:00:00Z',
              isCurrent: false,
            },
          ],
        }), { status: 200 })
      }
      if (url.includes('/compare?')) {
        return new Response(JSON.stringify({
          nodeId: 'node-pptx',
          kind: 4,
          compareMode: 'binary_meta',
          identical: false,
          viewerSupported: false,
          base: { id: 'r1', revisionNumber: 1, length: 42000, sha256: 'aaa', contentType: 'application/octet-stream', createdAt: '2026-11-14T09:00:00Z', authorDisplayName: 'Alice' },
          target: { id: 'r2', revisionNumber: 2, length: 50000, sha256: 'bbb', contentType: 'application/octet-stream', createdAt: '2026-11-14T11:00:00Z', authorDisplayName: 'Alice' },
          summary: { addedLines: 0, removedLines: 0, hunkCount: 0, deltaBytes: 8000, patchTruncated: false },
          unifiedDiff: null,
          blockDiffs: [],
        }), { status: 200 })
      }
      if (url.endsWith('/restore')) {
        return new Response(JSON.stringify({
          restored: true,
          alreadyCurrent: false,
          nodeId: 'node-pptx',
          revisionId: 'r3',
          revisionNumber: 3,
          restoredFromRevisionId: 'r1',
          restoredFromRevisionNumber: 1,
        }), { status: 200 })
      }
      throw new Error(`unexpected ${url}`)
    })
    globalThis.fetch = fetchMock as typeof fetch

    const closeSpy = vi.fn()
    const offline = ref(true)
    const restoredSpy = vi.fn()
    mountComponent(() =>
      h(HistoryDrawer, {
        open: true,
        workspaceId: 'ws-1',
        node: node.value,
        currentTag: '"r2"',
        canWrite: true,
        compact: true,
        offline: offline.value,
        onRestored: restoredSpy,
        onClose: closeSpy,
      }),
    )

    await flushUi()
    const drawer = document.body.querySelector('.history-drawer')!
    expect(drawer.textContent).toContain('当前处于离线状态')
    expect(fetchMock).not.toHaveBeenCalled()

    const hdrFsBtn = drawer.querySelector<HTMLButtonElement>('button[aria-label="全屏查看"]')!
    hdrFsBtn.click()
    await flushUi(2)
    expect(drawer.classList.contains('is-fullscreen')).toBe(true)
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushUi(2)
    expect(drawer.classList.contains('is-fullscreen')).toBe(false)
    expect(closeSpy).not.toHaveBeenCalled()

    offline.value = false
    await flushUi()
    expect(drawer.textContent).toContain('共 3 个版本')
    expect(drawer.textContent).toContain('加载更早版本')

    const compareTab = Array.from(drawer.querySelectorAll('button')).find(b => b.textContent?.includes('差异对比'))!
    compareTab.click()
    await flushUi()
    expect(drawer.textContent).toContain('仅支持查看当前最新版本的幻灯片')

    const timelineTab = Array.from(drawer.querySelectorAll('button')).find(b => b.textContent?.includes('版本时间轴'))!
    timelineTab.click()
    await flushUi()

    const revActionIcons = Array.from(drawer.querySelectorAll<HTMLElement>('.rev-actions .rev-icon-btn'))
    expect(revActionIcons.length).toBeGreaterThan(0)
    for (const el of revActionIcons) {
      expect(el.textContent?.trim()).toBe('')
      expect(el.querySelector('svg')).not.toBeNull()
    }

    const restoreBtn = drawer.querySelector<HTMLButtonElement>('button[aria-label="恢复此版"]')!
    restoreBtn.click()
    await flushUi()

    const confirmBtn = Array.from(drawer.querySelectorAll('button')).find(b => b.textContent?.includes('确认恢复为此版本'))!
    confirmBtn.click()
    await flushUi()

    expect(restoredSpy).toHaveBeenCalledOnce()
    expect(restoredSpy.mock.calls[0][0].revisionNumber).toBe(3)
  })

  it('renders plain-text attachment (.json) text_diff with TextDiffViewer and 1 MiB cutoff notice (T5.1)', async () => {
    const jsonNode: FileNode = {
      id: 'node-json',
      name: 'config.json',
      kind: 4,
      description: '',
      tags: [],
      treeVersion: 2,
      currentRevisionId: 'rev-2',
      path: 'config.json',
      isLeaf: true,
    }
    const items = [
      {
        id: 'rev-2',
        revisionNumber: 2,
        parentRevisionId: 'rev-1',
        restoredFromRevisionId: null,
        restoredFromRevisionNumber: null,
        authorUserId: 'u-1',
        authorDisplayName: 'Bob',
        sourceKind: 'web',
        sourceClientId: 'web',
        note: null,
        contentType: 'application/octet-stream',
        length: 32,
        sha256: '2222222222222222',
        createdAt: '2026-11-14T11:00:00Z',
        isCurrent: true,
      },
      {
        id: 'rev-1',
        revisionNumber: 1,
        parentRevisionId: null,
        restoredFromRevisionId: null,
        restoredFromRevisionNumber: null,
        authorUserId: 'u-1',
        authorDisplayName: 'Alice',
        sourceKind: 'web',
        sourceClientId: 'web',
        note: null,
        contentType: 'application/octet-stream',
        length: 30,
        sha256: '1111111111111111',
        createdAt: '2026-11-14T10:00:00Z',
        isCurrent: false,
      },
    ]

    let sizeLimitMode = false
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes('/revisions?')) {
        return new Response(JSON.stringify({
          nodeId: 'node-json',
          name: 'config.json',
          kind: 4,
          currentRevisionId: 'rev-2',
          currentRevisionNumber: 2,
          totalCount: 2,
          hasMore: false,
          nextBeforeRevisionNumber: null,
          items,
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/compare?')) {
        if (sizeLimitMode) {
          return new Response(JSON.stringify({
            nodeId: 'node-json',
            kind: 4,
            compareMode: 'too_large',
            identical: false,
            base: items[1],
            target: items[0],
            summary: { addedLines: 0, removedLines: 0, hunkCount: 0, deltaBytes: 1200000, patchTruncated: false },
            unifiedDiff: null,
            blockDiffs: [],
            exceededReason: 'size_limit',
          }), { status: 200, headers: { 'Content-Type': 'application/json' } })
        }
        return new Response(JSON.stringify({
          nodeId: 'node-json',
          kind: 4,
          compareMode: 'text_diff',
          identical: false,
          base: items[1],
          target: items[0],
          summary: { addedLines: 1, removedLines: 1, hunkCount: 1, deltaBytes: 2, patchTruncated: false },
          unifiedDiff: '@@ -1,1 +1,1 @@\n-{"v":1}\n+{"v":2}\n',
          blockDiffs: [],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/revisions/rev-1/content')) return new Response('{"v":1}\n', { status: 200 })
      if (url.includes('/revisions/rev-2/content')) return new Response('{"v":2}\n', { status: 200 })
      return new Response('{}', { status: 200 })
    }) as typeof fetch

    const open = ref(true)
    mountComponent(() =>
      h(HistoryDrawer, {
        open: open.value,
        workspaceId: 'ws-1',
        node: jsonNode,
        currentTag: '"rev-2"',
        canWrite: true,
        compact: false,
      }),
    )

    await flushUi(12)
    const drawer = document.body.querySelector('.history-drawer')!
    expect(drawer.querySelector('.cm-mergeView, .cm-editor')).not.toBeNull()
    expect(drawer.textContent).toContain('下载 v1')
    expect(drawer.textContent).toContain('下载 v2')

    sizeLimitMode = true
    const swapBtn = drawer.querySelector('button[aria-label="交换对比方向"]') as HTMLButtonElement
    swapBtn.click()
    await flushUi(10)
    expect(drawer.textContent).toContain('1 MiB 纯文本对比限制')
  })

  it('displays read-only historical discussions filtered by sourceRevisionId and emits jumpToCurrent (T5.2 / VH-19)', async () => {
    const requestedUrls: string[] = []
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      requestedUrls.push(url)
      return new Response(JSON.stringify({
        revisionId: 'rev-current',
        items: [
          {
            id: 'thread-v1',
            state: 'open',
            anchorState: 'orphaned',
            quoteExcerpt: 'old heading paragraph',
            anchorKind: 'text_quote',
            resolvedStart: null,
            resolvedEnd: null,
            resolvedBlockKey: null,
            sourceRevisionId: 'rev-1',
            version: 1,
            createdAt: '2026-11-14T10:00:00Z',
            lastActivityAt: '2026-11-14T10:00:00Z',
            commentCount: 1,
            comments: [
              {
                id: 'c-1',
                authorUserId: 'u-1',
                authorDisplayName: 'Alice',
                body: '请确认历史段落表述',
                deleted: false,
                editedAt: null,
                createdAt: '2026-11-14T10:00:00Z',
                version: 1,
                isOwn: false,
              },
            ],
          },
        ],
        nextCursor: null,
        unresolvedCount: 1,
        orphanedCount: 1,
        partial: false,
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }) as typeof fetch

    const jumpSpy = vi.fn()
    const closeSpy = vi.fn()
    const host = mountComponent(() =>
      h(DiscussionPanel, {
        workspaceId: 'ws-1',
        nodeId: 'node-1',
        revision: 'rev-current',
        compact: false,
        canModerate: true,
        offline: false,
        readonly: true,
        viewedRevisionId: 'rev-1',
        viewedRevisionNumber: 1,
        pendingSelection: null,
        activeThreadId: null,
        onJumpToCurrent: jumpSpy,
        onClose: closeSpy,
      }),
    )

    await flushUi(8)
    const closeBtn = host.querySelector<HTMLButtonElement>('button[aria-label="关闭讨论"]')
    expect(closeBtn).not.toBeNull()
    expect(closeBtn?.querySelector('svg')).not.toBeNull()
    closeBtn!.click()
    expect(closeSpy).toHaveBeenCalledOnce()

    expect(requestedUrls.some(url => url.includes('sourceRevisionId=rev-1'))).toBe(true)
    expect(host.textContent).toContain('正在只读查看创建于 v1 的讨论')
    expect(host.textContent).toContain('创建于 v1')
    expect(host.querySelector('textarea')).toBeNull()

    const jumpBtn = Array.from(host.querySelectorAll('button')).find(b => b.textContent?.includes('跳回当前版本定位'))!
    jumpBtn.click()
    await flushUi()
    expect(jumpSpy).toHaveBeenCalledWith('thread-v1')
  })

  it('adapts RenderedDiffViewer, HistoryDrawer, and ConflictDiffDialog for compact viewports (MS3)', async () => {
    const renderedHost = mountComponent(() =>
      h(RenderedDiffViewer, {
        workspaceId: 'ws-1',
        nodeId: 'node-1',
        nodeKind: 1,
        baseRevisionId: 'rev-2',
        baseNumber: 2,
        targetRevisionId: 'rev-5',
        targetNumber: 5,
        blockDiffs: [],
        compact: true,
      }),
    )
    await flushUi(4)
    const pills = Array.from(renderedHost.querySelectorAll<HTMLButtonElement>('.diff-version-pill'))
    expect(pills.map(p => p.textContent?.trim())).toEqual(['基准 v2', '目标 v5'])

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      if (url.includes('/compare')) {
        return new Response(JSON.stringify({
          base: {
            id: 'rev-1', revisionNumber: 1, createdAt: '2026-11-14T10:00:00Z',
            authorDisplayName: 'Alice', sourceKind: 1, length: 1024, sha256: 'aaaa1111bbbb2222cccc3333', note: '',
          },
          target: {
            id: 'rev-2', revisionNumber: 2, createdAt: '2026-11-15T10:00:00Z',
            authorDisplayName: 'Bob', sourceKind: 1, length: 2048, sha256: 'dddd4444eeee5555ffff6666', note: '',
          },
          compareMode: 'meta_only',
          summary: { addedLines: 0, removedLines: 0, deltaBytes: 1024, hunkCount: 0 },
          blockDiffs: [],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify({
        items: [
          {
            id: 'rev-2', revisionNumber: 2, createdAt: '2026-11-15T10:00:00Z',
            authorDisplayName: 'Bob', sourceKind: 1, length: 2048, sha256: 'dddd4444eeee5555ffff6666',
            note: '新版包', isCurrent: true,
          },
          {
            id: 'rev-1', revisionNumber: 1, createdAt: '2026-11-14T10:00:00Z',
            authorDisplayName: 'Alice', sourceKind: 1, length: 1024, sha256: 'aaaa1111bbbb2222cccc3333',
            note: '初版包', isCurrent: false,
          },
        ],
        totalCount: 2,
        hasMore: false,
        nextCursor: null,
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }) as typeof fetch

    const drawerMount = mountComponent(() =>
      h(HistoryDrawer, {
        open: true,
        workspaceId: 'ws-1',
        node: {
          id: 'node-bin',
          parentId: 'root',
          name: 'report.zip',
          path: 'report.zip',
          kind: 4,
          currentRevisionId: 'rev-2',
          treeVersion: 1,
          description: '',
          tags: [],
          isLeaf: true,
        },
        currentTag: '"rev2"',
        canWrite: true,
        compact: true,
      }),
    )
    await flushUi(8)
    const drawerEl = document.body.querySelector<HTMLElement>('.history-drawer')
    expect(drawerEl?.classList.contains('is-compact')).toBe(true)

    const compareTabBtn = Array.from(drawerEl?.querySelectorAll<HTMLButtonElement>('.compact-section-tabs button') ?? [])
      .find(b => b.textContent?.includes('差异对比'))
    compareTabBtn?.click()
    await flushUi(6)

    expect(drawerEl?.querySelector('.meta-compare-cards')).not.toBeNull()
    expect(drawerEl?.querySelector('.meta-compare-table')).toBeNull()
    const backBtn = drawerEl?.querySelector<HTMLButtonElement>('.compact-back-timeline')
    expect(backBtn).not.toBeNull()
    backBtn?.click()
    await flushUi(2)
    expect(drawerEl?.querySelector<HTMLElement>('.timeline-pane')?.style.display).not.toBe('none')

    mountComponent(() =>
      h(ConflictDiffDialog, {
        open: true,
        fileName: 'notes.md',
        serverContent: 'server',
        localContent: 'local',
        compact: true,
      }),
    )
    await flushUi(8)
    expect(document.body.querySelector('.el-dialog.is-fullscreen.mobile-fullscreen-dialog')).not.toBeNull()
    expect(document.body.querySelector('.conflict-footer-actions.is-compact')).not.toBeNull()
    expect(drawerMount).toBeTruthy()
  })
})
