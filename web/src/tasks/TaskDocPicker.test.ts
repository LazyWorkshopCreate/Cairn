import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SearchResponse } from '../api'
import TaskDocPicker from './TaskDocPicker.vue'

const apiMock = vi.fn<(...args: unknown[]) => Promise<unknown>>()
vi.mock('../api', async importOriginal => {
  const actual = await importOriginal<typeof import('../api')>()
  return {
    ...actual,
    api: (...args: unknown[]) => apiMock(...args),
  }
})

async function flush() {
  await Promise.resolve()
  await nextTick()
  await Promise.resolve()
  await nextTick()
}

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(res => { resolve = res })
  return { promise, resolve }
}

const apps: App[] = []
function mountPicker(onPick = vi.fn()) {
  const host = document.createElement('div')
  document.body.appendChild(host)
  const app = createApp({ render: () => h(TaskDocPicker, { projectId: 'proj-1', onPick }) })
  app.mount(host)
  apps.push(app)
  return { host, onPick }
}

describe('TaskDocPicker built-in document search', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    apiMock.mockReset()
    apiMock.mockImplementation(async (path: unknown) => {
      const p = String(path)
      if (p === '/v1/workspaces') {
        return {
          defaultWorkspaceId: 'ws-1',
          workspaces: [
            { id: 'ws-1', ownerUserId: 'owner', name: '个人库', description: '', tags: [], metadataVersion: 1 },
            { id: 'ws-2', ownerUserId: 'owner', name: '项目库', description: '', tags: [], metadataVersion: 1 },
          ],
        }
      }
      if (p === '/v1/projects/proj-1') {
        return { effectiveWorkspaces: [{ id: 'ws-2', accessible: true }] }
      }
      if (p.includes('/files/tree')) {
        return {
          nodes: [
            { id: 'dir-1', name: '设计', kind: 0, hasChildren: true, currentRevisionId: null },
            { id: 'doc-tree', name: '目录文档.md', kind: 1, hasChildren: false, currentRevisionId: 'r1' },
          ],
        }
      }
      return { results: [], totalReturned: 0, nextCursor: null, hasMore: false }
    })
  })

  afterEach(() => {
    while (apps.length) apps.pop()!.unmount()
    document.body.innerHTML = ''
    vi.useRealTimers()
  })

  it('searches /v1/search?type=document&workspaceId=... with 200ms debounce, highlights safely, and picks hit', async () => {
    const { host, onPick } = mountPicker()
    await flush()

    const searchInput = host.querySelector<HTMLInputElement>('input[type="search"]')!
    expect(searchInput).not.toBeNull()

    apiMock.mockResolvedValueOnce({
      results: [
        {
          type: 'markdown',
          workspaceId: 'ws-2',
          siteId: null,
          fileNodeId: 'doc-search-1',
          path: 'specs/search.md',
          name: '检索方案 <script>alert(1)</script>',
          snippet: '使用词法检索与<b>高亮</b>',
          highlightTerms: ['检索'],
        },
      ],
      totalReturned: 1,
      nextCursor: null,
      hasMore: false,
    } satisfies SearchResponse)

    searchInput.value = '检索'
    searchInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(199)
    await flush()
    expect(apiMock.mock.calls.some(([p]) => String(p).startsWith('/v1/search?'))).toBe(false)

    vi.advanceTimersByTime(1)
    await flush()

    const searchCall = apiMock.mock.calls.find(([p]) => String(p).startsWith('/v1/search?'))
    expect(searchCall).toBeTruthy()
    expect(String(searchCall![0])).toContain('type=document')
    expect(String(searchCall![0])).toContain('workspaceId=ws-2')
    expect(String(searchCall![0])).toContain('q=%E6%A3%80%E7%B4%A2')
    expect((searchCall![1] as { networkOnly?: boolean; signal?: AbortSignal }).networkOnly).toBe(true)
    expect((searchCall![1] as { signal?: AbortSignal }).signal).toBeInstanceOf(AbortSignal)

    expect(host.querySelector('script')).toBeNull()
    expect(host.querySelector('.picker-hit-title mark.picker-mark')?.textContent).toBe('检索')
    expect(host.querySelector('.picker-hit-title')?.textContent).toContain('<script>alert(1)</script>')

    host.querySelector<HTMLButtonElement>('.picker-search-item button')!.click()
    expect(onPick).toHaveBeenCalledWith({
      workspaceId: 'ws-2',
      nodeId: 'doc-search-1',
      name: '检索方案 <script>alert(1)</script>',
    })

    // Clear restores directory listing
    host.querySelector<HTMLButtonElement>('.picker-search-clear')!.click()
    await flush()
    expect(host.textContent).toContain('目录文档.md')
  })

  it('aborts in-flight search requests on newer query or unmount and suppresses out-of-order results', async () => {
    const first = deferred<SearchResponse>()
    const second = deferred<SearchResponse>()
    const signals: AbortSignal[] = []

    const { host } = mountPicker()
    await flush()

    apiMock.mockImplementation((path, init) => {
      if (String(path).startsWith('/v1/search?')) {
        signals.push((init as RequestInit).signal!)
        return signals.length === 1 ? first.promise : second.promise
      }
      return Promise.resolve({ nodes: [] })
    })

    const searchInput = host.querySelector<HTMLInputElement>('input[type="search"]')!
    searchInput.value = '甲'
    searchInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(200)
    await flush()

    searchInput.value = '乙'
    searchInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(200)
    await flush()

    expect(signals).toHaveLength(2)
    expect(signals[0]!.aborted).toBe(true)

    second.resolve({
      results: [{ type: 'markdown', workspaceId: 'ws-2', siteId: null, fileNodeId: 'n2', path: 'b.md', name: '最新文档' }],
      nextCursor: null,
      hasMore: false,
    })
    await flush()
    expect(host.textContent).toContain('最新文档')

    first.resolve({
      results: [{ type: 'markdown', workspaceId: 'ws-2', siteId: null, fileNodeId: 'n1', path: 'a.md', name: '过期文档' }],
      nextCursor: null,
      hasMore: false,
    })
    await flush()
    expect(host.textContent).toContain('最新文档')
    expect(host.textContent).not.toContain('过期文档')

    // Changing workspace triggers fresh search; unmount aborts it
    const pendingOnUnmount = deferred<SearchResponse>()
    let lastSignal: AbortSignal | undefined
    apiMock.mockImplementation((path, init) => {
      if (String(path).startsWith('/v1/search?')) {
        lastSignal = (init as RequestInit).signal!
        return pendingOnUnmount.promise
      }
      return Promise.resolve({ nodes: [] })
    })
    const select = host.querySelector<HTMLSelectElement>('select')!
    select.value = 'ws-1'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(lastSignal?.aborted).toBe(false)

    apps.pop()!.unmount()
    expect(lastSignal?.aborted).toBe(true)
  })

  it('immediately aborts in-flight query A on typing B before 200ms and filters out cross-workspace hits', async () => {
    const signals: AbortSignal[] = []
    const { host } = mountPicker()
    await flush()

    apiMock.mockImplementation((path, init) => {
      if (String(path).startsWith('/v1/search?')) {
        signals.push((init as RequestInit).signal!)
        if (signals.length === 1) return deferred<SearchResponse>().promise
        return Promise.resolve({
          results: [
            { type: 'markdown', workspaceId: 'ws-2', siteId: null, fileNodeId: 'ok-doc', path: 'ok.md', name: '本空间文档' },
            { type: 'markdown', workspaceId: 'ws-other', siteId: null, fileNodeId: 'bad-doc', path: 'bad.md', name: '跨空间泄漏文档' },
          ],
          nextCursor: null,
          hasMore: false,
        } satisfies SearchResponse)
      }
      return Promise.resolve({ nodes: [] })
    })

    const searchInput = host.querySelector<HTMLInputElement>('input[type="search"]')!
    searchInput.value = '甲'
    searchInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(200)
    await flush()
    expect(signals).toHaveLength(1)
    expect(signals[0]!.aborted).toBe(false)

    // Typing B MUST immediately abort in-flight query A BEFORE 200ms debounce expires
    searchInput.value = '乙'
    searchInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    expect(signals[0]!.aborted).toBe(true)
    expect(signals).toHaveLength(1)

    vi.advanceTimersByTime(200)
    await flush()
    expect(signals).toHaveLength(2)
    expect(host.textContent).toContain('本空间文档')
    expect(host.textContent).not.toContain('跨空间泄漏文档')
  })
})
