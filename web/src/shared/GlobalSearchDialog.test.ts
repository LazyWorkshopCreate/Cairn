import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiError, type SearchHit, type SearchResponse } from '../api'
import {
  isLocalSearchFallbackError,
  supportsLocalSearchType,
  type LocalSearchHit,
} from '../desktop/sync'
import { listRequirements } from '../tasks/requirementsApi'
import { buildSitePreviewUrl, navigateToSearchHit, resolveSearchHitRoute } from '../workbench/searchNavigation'
import GlobalSearchDialog from './GlobalSearchDialog.vue'
import { splitFtsHighlightSegments, splitHighlightSegments } from './searchHighlight'

const apiMock = vi.fn<(...args: unknown[]) => Promise<unknown>>()
const localSearchMock = vi.fn<(query: string, limit?: number) => Promise<LocalSearchHit[]>>()
const desktopOfflineMock = vi.fn<() => boolean>(() => false)
const isDesktopShellMock = vi.fn<() => boolean>(() => false)

vi.mock('../api', async importOriginal => {
  const actual = await importOriginal<typeof import('../api')>()
  return {
    ...actual,
    api: (...args: unknown[]) => apiMock(...args),
  }
})

vi.mock('../desktop/sync', async importOriginal => {
  const actual = await importOriginal<typeof import('../desktop/sync')>()
  return {
    ...actual,
    localSearch: (...args: [string, number?]) => localSearchMock(...args),
  }
})

vi.mock('../desktop/bridge', () => ({
  desktopOffline: () => desktopOfflineMock(),
}))

vi.mock('../platform', () => ({
  isDesktopShell: () => isDesktopShellMock(),
}))

function sampleHit(overrides: Partial<SearchHit> = {}): SearchHit {
  return {
    type: 'markdown',
    workspaceId: 'ws-1',
    siteId: null,
    fileNodeId: 'node-1',
    path: 'guides/auth.md',
    name: '鉴权设计指南',
    description: '说明单用户配对与令牌边界',
    humanTags: ['安全'],
    generatedTags: ['鉴权'],
    summary: '涵盖回环会话与配对流程',
    securityRiskLevel: 'none',
    score: 12.5,
    snippet: '通过配对码完成设备授权',
    highlightTerms: ['配对'],
    pagePath: null,
    headingPath: '## 配对流程',
    status: null,
    projectId: null,
    requirementId: null,
    taskId: null,
    updatedAt: '2026-12-20T08:00:00Z',
    ...overrides,
  }
}

function searchResp(results: SearchHit[], overrides: Partial<SearchResponse> = {}): SearchResponse {
  return {
    results,
    totalReturned: results.length,
    nextCursor: null,
    hasMore: false,
    ...overrides,
  }
}

async function flush() {
  await Promise.resolve()
  await nextTick()
  await Promise.resolve()
  await nextTick()
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason?: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

const apps: App[] = []
function mountDialog(options: {
  open?: boolean
  initialQuery?: string
  initialTag?: string
  initialType?: string
  compact?: boolean
  onSelect?: (hit: SearchHit) => void
} = {}) {
  const open = ref(options.open ?? true)
  const host = document.createElement('div')
  document.body.appendChild(host)
  const app = createApp({
    render: () =>
      h(GlobalSearchDialog, {
        open: open.value,
        initialQuery: options.initialQuery ?? '',
        initialTag: options.initialTag ?? '',
        initialType: options.initialType ?? '',
        compact: options.compact ?? false,
        'onUpdate:open': (v: boolean) => { open.value = v },
        onSelect: options.onSelect ?? (() => {}),
      }),
  })
  app.mount(host)
  apps.push(app)
  return { host, open }
}

function queryInput() {
  return document.body.querySelector<HTMLInputElement>('#search-dialog-query')!
}

describe('GlobalSearchDialog, searchHighlight, searchNavigation & Desktop fallback', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    apiMock.mockReset()
    localSearchMock.mockReset()
    desktopOfflineMock.mockReturnValue(false)
    isDesktopShellMock.mockReturnValue(false)
    document.body.innerHTML = ''
  })

  afterEach(() => {
    while (apps.length) apps.pop()!.unmount()
    document.body.innerHTML = ''
    vi.useRealTimers()
  })

  it('contains zero v-html directives in search components and helpers', () => {
    for (const rel of ['GlobalSearchDialog.vue', 'searchHighlight.ts', '../tasks/TaskDocPicker.vue']) {
      const src = readFileSync(resolve(__dirname, rel), 'utf8')
      expect(src, `${rel} must never use v-html`).not.toMatch(/\bv-html\s*=/)
    }
  })

  it('splits plain text and FTS5 highlight markers safely without interpreting HTML', () => {
    const plain = splitHighlightSegments('<img src=x onerror=alert(1)> 站点权限', ['权限'])
    expect(plain).toEqual([
      { text: '<img src=x onerror=alert(1)> 站点', match: false },
      { text: '权限', match: true },
    ])

    const fts = splitFtsHighlightSegments('前缀 <b>安全</b> <script>alert(1)</script> <b>配对</b> <b>未闭合', ['安全'])
    expect(fts).toEqual([
      { text: '前缀 ', match: false },
      { text: '安全', match: true },
      { text: ' <script>alert(1)</script> ', match: false },
      { text: '配对', match: true },
      { text: ' <b>未闭合', match: false },
    ])

    const fallback = splitFtsHighlightSegments('无标签的短词 锁 检查', ['锁'])
    expect(fallback).toEqual([
      { text: '无标签的短词 ', match: false },
      { text: '锁', match: true },
      { text: ' 检查', match: false },
    ])
  })

  it('opens with Cmd/Ctrl+K, ignores editable inputs, and allows data-global-search-trigger', async () => {
    const { open } = mountDialog({ open: false })
    await flush()

    const normalInput = document.createElement('input')
    document.body.appendChild(normalInput)
    normalInput.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true }))
    await flush()
    expect(open.value).toBe(false)

    const triggerInput = document.createElement('input')
    triggerInput.setAttribute('data-global-search-trigger', 'true')
    document.body.appendChild(triggerInput)
    triggerInput.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', metaKey: true, bubbles: true, cancelable: true }))
    await flush()
    expect(open.value).toBe(true)

    open.value = false
    await flush()
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true }))
    await flush()
    expect(open.value).toBe(true)
  })

  it('renders all 7 category tabs, debounces 200ms, aborts stale requests, and ignores out-of-order responses', async () => {
    const first = deferred<SearchResponse>()
    const second = deferred<SearchResponse>()
    const signals: AbortSignal[] = []
    apiMock.mockImplementation((_path, init) => {
      signals.push((init as RequestInit).signal!)
      return signals.length === 1 ? first.promise : second.promise
    })

    mountDialog()
    await flush()

    const tabs = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
    expect(tabs.map(t => t.textContent?.trim())).toEqual(['全部', '需求', '任务', '文档', '站点', '空间', '项目'])

    const input = queryInput()
    input.value = '权限'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()

    vi.advanceTimersByTime(199)
    await flush()
    expect(apiMock).not.toHaveBeenCalled()

    vi.advanceTimersByTime(1)
    await flush()
    expect(apiMock).toHaveBeenCalledTimes(1)
    expect(String(apiMock.mock.calls[0]?.[0])).toContain('q=%E6%9D%83%E9%99%90')
    expect(signals[0]!.aborted).toBe(false)

    // Switch tab to 文档 (document) while first request is still pending
    tabs[3]!.click()
    await flush()
    expect(signals[0]!.aborted).toBe(true)
    expect(apiMock).toHaveBeenCalledTimes(2)
    expect(String(apiMock.mock.calls[1]?.[0])).toContain('type=document')

    // Second resolves first with newer results
    second.resolve(searchResp([sampleHit({ fileNodeId: 'new-1', name: '新结果' })]))
    await flush()
    expect(document.body.textContent).toContain('新结果')

    // First resolves later (stale) and must NOT overwrite newer results
    first.resolve(searchResp([sampleHit({ fileNodeId: 'old-1', name: '过期旧结果' })]))
    await flush()
    expect(document.body.textContent).toContain('新结果')
    expect(document.body.textContent).not.toContain('过期旧结果')
  })

  it('supports cursor pagination ("加载更多") with deduplication and handles missing optional fields', async () => {
    apiMock
      .mockResolvedValueOnce(
        searchResp(
          [
            {
              type: 'task',
              workspaceId: null,
              siteId: null,
              fileNodeId: null,
              path: '核心项目',
              name: '兼容无可选字段任务',
              tags: ['后端'],
              projectId: 'p1',
              taskId: 't1',
              status: 'in_progress',
            },
          ],
          { nextCursor: 'cur-2', hasMore: true },
        ),
      )
      .mockResolvedValueOnce(
        searchResp(
          [
            sampleHit({ type: 'task', fileNodeId: null, projectId: 'p1', taskId: 't1', name: '重复任务' }),
            sampleHit({ type: 'requirement', fileNodeId: null, projectId: 'p1', requirementId: 'r1', name: '需求二', status: 'active' }),
          ],
          { nextCursor: null, hasMore: false },
        ),
      )

    mountDialog({ initialQuery: '任务' })
    await flush()
    expect(document.body.textContent).toContain('兼容无可选字段任务')
    expect(document.body.textContent).toContain('# 后端')

    const moreBtn = document.body.querySelector<HTMLButtonElement>('[data-search-action="load-more"]')!
    expect(moreBtn).not.toBeNull()
    moreBtn.click()
    await flush()

    expect(apiMock).toHaveBeenCalledTimes(2)
    expect(String(apiMock.mock.calls[1]?.[0])).toContain('cursor=cur-2')
    const options = document.body.querySelectorAll('[role="option"]')
    expect(options).toHaveLength(2)
    expect(document.body.textContent).toContain('需求二')
    expect(document.body.querySelector('[data-search-action="load-more"]')).toBeNull()
  })

  it('supports keyboard navigation (ArrowDown / ArrowUp / Enter / Escape)', async () => {
    const onSelect = vi.fn()
    apiMock.mockResolvedValueOnce(
      searchResp([
        sampleHit({ fileNodeId: 'n1', name: '结果一' }),
        sampleHit({ fileNodeId: 'n2', name: '结果二' }),
      ]),
    )
    const { open } = mountDialog({ initialQuery: '结果', onSelect })
    await flush()

    const shell = document.body.querySelector<HTMLElement>('.gs-shell')!
    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }))
    await flush()
    expect(document.body.querySelector('#global-search-option-1')?.getAttribute('aria-selected')).toBe('true')

    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', bubbles: true, cancelable: true }))
    await flush()
    expect(document.body.querySelector('#global-search-option-0')?.getAttribute('aria-selected')).toBe('true')

    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }))
    await flush()
    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))
    await flush()
    expect(onSelect).toHaveBeenCalledTimes(1)
    expect(onSelect.mock.calls[0]?.[0]).toMatchObject({ fileNodeId: 'n2' })
    expect(open.value).toBe(false)

    open.value = true
    await flush()
    const reopenedShell = document.body.querySelector<HTMLElement>('.gs-shell')!
    reopenedShell.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    await flush()
    expect(open.value).toBe(false)
  })

  it('navigates all 7 hit types including BUG-05 workspace switching', async () => {
    expect(resolveSearchHitRoute(sampleHit({ type: 'workspace', workspaceId: 'ws-2', fileNodeId: null }))).toEqual({
      name: 'knowledge',
      params: { workspaceId: 'ws-2' },
    })
    expect(resolveSearchHitRoute(sampleHit({ type: 'project', projectId: 'p-1', fileNodeId: null }))).toEqual({
      name: 'tasks',
      params: { projectId: 'p-1' },
    })
    expect(resolveSearchHitRoute(sampleHit({ type: 'requirement', projectId: 'p-1', requirementId: 'req-1', fileNodeId: null }))).toEqual({
      name: 'taskRequirementDetail',
      params: { projectId: 'p-1', requirementId: 'req-1' },
    })
    expect(resolveSearchHitRoute(sampleHit({ type: 'task', projectId: 'p-1', taskId: 'task-1', fileNodeId: null }))).toEqual({
      name: 'taskDetail',
      params: { projectId: 'p-1', taskId: 'task-1' },
    })
    expect(resolveSearchHitRoute(sampleHit({ type: 'document', workspaceId: 'ws-1', fileNodeId: 'f-1', path: 'a/b.md', headingPath: '概述' }))).toEqual({
      name: 'file',
      params: { workspaceId: 'ws-1', fileId: 'f-1' },
      query: { panel: 'preview', path: 'a/b.md', heading: '概述' },
    })
    expect(resolveSearchHitRoute(sampleHit({ type: 'site', siteId: 's-1', fileNodeId: null, pagePath: 'docs/intro.html', headingPath: null }))).toEqual({
      name: 'sites',
      params: { siteId: 's-1' },
      query: { panel: 'preview', pagePath: 'docs/intro.html' },
    })

    const deps = {
      currentWorkspaceId: () => 'ws-1',
      hasWorkspace: (id: string) => id === 'ws-1',
      reloadWorkspaces: vi.fn(async () => {}),
      switchWorkspace: vi.fn(async () => true),
      navigate: vi.fn(async () => {}),
    }
    const ok = await navigateToSearchHit(sampleHit({ type: 'workspace', workspaceId: 'ws-2', fileNodeId: null }), deps)
    expect(ok).toBe(true)
    expect(deps.reloadWorkspaces).toHaveBeenCalledTimes(1)
    expect(deps.switchWorkspace).toHaveBeenCalledWith('ws-2')
    expect(deps.navigate).toHaveBeenCalledWith({ name: 'knowledge', params: { workspaceId: 'ws-2' } })
  })

  it('falls back to Desktop FTS5 only on offline, network error, or 5xx, and renders XSS strictly as plain text', async () => {
    isDesktopShellMock.mockReturnValue(true)
    desktopOfflineMock.mockReturnValue(true)
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    localSearchMock.mockResolvedValueOnce([
      {
        nodeId: 'doc-1',
        workspaceId: 'ws-1',
        name: '离线安全文档.md',
        snippet: '命中 <b>权限</b> <img src=x onerror=alert(1)>',
      },
    ])

    mountDialog({ initialQuery: '权限' })
    await flush()

    expect(localSearchMock).toHaveBeenCalledWith('权限', 20)
    expect(document.body.querySelector('.gs-fallback-banner')).not.toBeNull()
    expect(document.body.querySelector('img')).toBeNull()
    const mark = document.body.querySelector('.gs-hit-snippet mark.gs-mark')
    expect(mark?.textContent).toBe('权限')
    expect(document.body.querySelector('.gs-hit-snippet')?.textContent).toContain('<img src=x onerror=alert(1)>')

    // 5xx also falls back
    desktopOfflineMock.mockReturnValue(false)
    apiMock.mockRejectedValueOnce(new ApiError(503, 'Service Unavailable'))
    localSearchMock.mockResolvedValueOnce([
      { nodeId: 'doc-2', workspaceId: 'ws-1', name: '故障回退.html', snippet: '<b>503</b> 回退' },
    ])
    const input = queryInput()
    input.value = '503'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(200)
    await flush()
    expect(localSearchMock).toHaveBeenCalledTimes(2)
    expect(document.body.textContent).toContain('故障回退.html')
  })

  it('NEVER falls back to local FTS5 on HTTP 401 or 403 even when offline hint is true', async () => {
    isDesktopShellMock.mockReturnValue(true)
    desktopOfflineMock.mockReturnValue(true)

    expect(isLocalSearchFallbackError(new ApiError(401, 'Unauthorized'), true)).toBe(false)
    expect(isLocalSearchFallbackError(new ApiError(403, 'Forbidden'), true)).toBe(false)
    expect(isLocalSearchFallbackError({ status: 401, message: 'network offline' }, true)).toBe(false)
    expect(isLocalSearchFallbackError('HTTP 403 Forbidden', true)).toBe(false)
    expect(isLocalSearchFallbackError('请求失败（401）', true)).toBe(false)
    expect(isLocalSearchFallbackError(new ApiError(502, 'Bad Gateway'), false)).toBe(true)
    expect(isLocalSearchFallbackError(new Error('Failed to fetch'), false)).toBe(true)

    apiMock.mockRejectedValueOnce(new ApiError(401, '登录已失效，请重新配对'))
    mountDialog({ initialQuery: '秘钥' })
    await flush()
    expect(localSearchMock).not.toHaveBeenCalled()
    expect(document.body.querySelector('.gs-fallback-banner')).toBeNull()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('登录已失效')

    apiMock.mockRejectedValueOnce(new ApiError(403, '无权访问'))
    const input = queryInput()
    input.value = '权限拒绝'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    vi.advanceTimersByTime(200)
    await flush()
    expect(localSearchMock).not.toHaveBeenCalled()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('无权访问')
  })

  it('passes AbortSignal in listRequirements and keeps abort cleanup in RequirementPanel/TaskPanel', async () => {
    apiMock.mockResolvedValueOnce({ items: [], totalCount: 0, page: 1, pageSize: 20, ungroupedTaskCount: 0, canCreateRequirement: true })
    const controller = new AbortController()
    await listRequirements('p-1', { q: '检索' }, controller.signal)
    expect(apiMock).toHaveBeenCalledWith(
      '/v1/projects/p-1/requirements?q=%E6%A3%80%E7%B4%A2',
      { networkOnly: true, signal: controller.signal },
    )

    const reqPanelSrc = readFileSync(resolve(__dirname, '../tasks/RequirementPanel.vue'), 'utf8')
    expect(reqPanelSrc).toContain('loadController?.abort()')
    expect(reqPanelSrc).toContain('onUnmounted(')
    const taskPanelSrc = readFileSync(resolve(__dirname, '../tasks/TaskPanel.vue'), 'utf8')
    expect(taskPanelSrc).toContain('reloadController?.abort()')
    expect(taskPanelSrc).toContain('moreController?.abort()')
  })

  it('validates recursive error chains in isLocalSearchFallbackError and supportsLocalSearchType', () => {
    expect(isLocalSearchFallbackError({ message: 'network offline', cause: { response: { status: 403 } } }, true)).toBe(false)
    expect(isLocalSearchFallbackError({ message: 'Failed to fetch', cause: new ApiError(400, 'Bad Request') }, true)).toBe(false)
    expect(isLocalSearchFallbackError({ message: 'Failed to fetch', cause: { response: { status: '401' } } }, false)).toBe(false)
    expect(isLocalSearchFallbackError({ status: '403' }, true)).toBe(false)
    expect(isLocalSearchFallbackError('凭据已失效，需要重新授权', true)).toBe(false)
    expect(isLocalSearchFallbackError({ message: 'offline', cause: new DOMException('aborted', 'AbortError') }, true)).toBe(false)
    expect(isLocalSearchFallbackError(new Error('database locked'), true)).toBe(false)
    expect(isLocalSearchFallbackError({ other: 'bad' }, true)).toBe(false)
    expect(isLocalSearchFallbackError(undefined, true)).toBe(false)
    expect(isLocalSearchFallbackError(null, true)).toBe(false)
    expect(isLocalSearchFallbackError(null, false)).toBe(false)
    expect(isLocalSearchFallbackError({ cause: new ApiError(503, 'Service Unavailable') }, false)).toBe(true)
    expect(isLocalSearchFallbackError({ response: { status: '503' } }, false)).toBe(true)
    expect(isLocalSearchFallbackError({ code: 'ECONNREFUSED' }, false)).toBe(true)
    expect(isLocalSearchFallbackError('网络连接暂不可用。', false)).toBe(true)
    expect(isLocalSearchFallbackError({ response: { status: 0 } }, false)).toBe(true)

    expect(supportsLocalSearchType('')).toBe(true)
    expect(supportsLocalSearchType('document')).toBe(true)
    expect(supportsLocalSearchType('markdown')).toBe(true)
    expect(supportsLocalSearchType('html')).toBe(true)
    expect(supportsLocalSearchType('task')).toBe(false)
    expect(supportsLocalSearchType('requirement')).toBe(false)
    expect(supportsLocalSearchType('site')).toBe(false)
  })

  it('immediately aborts in-flight query A on typing B, guards Enter while loading, and clears stale hits/cursor on B failure', async () => {
    const signals: AbortSignal[] = []
    const reqB = deferred<SearchResponse>()

    apiMock.mockImplementation((path, init) => {
      const sig = (init as RequestInit).signal!
      signals.push(sig)
      if (String(path).includes('q=A')) {
        if (signals.length === 1) {
          return Promise.resolve(
            searchResp([sampleHit({ fileNodeId: 'hit-a', name: '结果A' })], { nextCursor: 'cur-a', hasMore: true }),
          )
        }
        return deferred<SearchResponse>().promise
      }
      return reqB.promise
    })

    const onSelect = vi.fn()
    mountDialog({ initialQuery: 'A', onSelect })
    await flush()
    expect(document.body.textContent).toContain('结果A')
    expect(document.body.querySelector('[data-search-action="load-more"]')).not.toBeNull()

    // Fire a second in-flight query A via tab click so we can verify immediate abort when typing B
    const tabs = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
    tabs[3]!.click()
    await flush()
    expect(signals).toHaveLength(2)
    expect(signals[1]!.aborted).toBe(false)

    // Typing B MUST immediately abort in-flight query A BEFORE 200ms debounce expires and clear stale hits
    const input = queryInput()
    input.value = 'B'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    expect(signals[1]!.aborted).toBe(true)
    await flush()
    expect(document.body.querySelector('[data-search-action="load-more"]')).toBeNull()
    expect(document.body.querySelectorAll('[role="option"]')).toHaveLength(0)

    // Debounce fires query B, which stays pending (loading = true)
    vi.advanceTimersByTime(200)
    await flush()
    expect(signals).toHaveLength(3)
    expect(document.body.querySelectorAll('[role="option"]')).toHaveLength(0)

    // Pressing Enter while B is loading MUST NOT open stale hit A
    const shell = document.body.querySelector<HTMLElement>('.gs-shell')!
    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))
    await flush()
    expect(onSelect).not.toHaveBeenCalled()
    expect(signals).toHaveLength(3)

    // Failing query B clears stale hits and cursor A
    reqB.reject(new ApiError(500, '服务端异常'))
    await flush()
    expect(document.body.textContent).not.toContain('结果A')
    expect(document.body.querySelector('[data-search-action="load-more"]')).toBeNull()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('服务端异常')
  })

  it('clears prior local fallback hits on subsequent 401/403 and ignores late localSearch rejections', async () => {
    isDesktopShellMock.mockReturnValue(true)
    desktopOfflineMock.mockReturnValue(true)

    // 1. First query falls back to local FTS5
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    localSearchMock.mockResolvedValueOnce([
      { nodeId: 'local-1', workspaceId: 'ws-1', name: '本地缓存文档.md', snippet: '命中 <b>缓存</b>' },
    ])
    mountDialog({ initialQuery: '缓存' })
    await flush()
    expect(document.body.textContent).toContain('本地缓存文档.md')
    expect(document.body.querySelector('.gs-fallback-banner')).not.toBeNull()

    // 2. Subsequent 403 clears prior local hits and shows error
    apiMock.mockRejectedValueOnce(new ApiError(403, '无权访问'))
    const input = queryInput()
    input.value = '受限'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    vi.advanceTimersByTime(200)
    await flush()
    expect(document.body.textContent).not.toContain('本地缓存文档.md')
    expect(document.body.querySelector('.gs-fallback-banner')).toBeNull()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('无权访问')

    // 3. Late localSearch rejection after a newer query started must NOT overwrite newer state
    const lateLocal = deferred<LocalSearchHit[]>()
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    localSearchMock.mockReturnValueOnce(lateLocal.promise)
    input.value = '慢回退'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    vi.advanceTimersByTime(200)
    await flush()

    apiMock.mockResolvedValueOnce(searchResp([sampleHit({ fileNodeId: 'fresh-1', name: '在线新结果' })]))
    input.value = '新查询'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    vi.advanceTimersByTime(200)
    await flush()
    expect(document.body.textContent).toContain('在线新结果')

    lateLocal.reject(new Error('late local failure'))
    await flush()
    expect(document.body.textContent).toContain('在线新结果')
    expect(document.body.querySelector('[role="alert"]')).toBeNull()
  })

  it('refuses localSearch fallback when tag filter or non-document category is active', async () => {
    isDesktopShellMock.mockReturnValue(true)
    desktopOfflineMock.mockReturnValue(true)

    // q + tag
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    mountDialog({ initialQuery: '权限', initialTag: '安全' })
    await flush()
    expect(localSearchMock).not.toHaveBeenCalled()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('不支持按标签筛选')

    // tag-only
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    const input = queryInput()
    input.value = ''
    input.dispatchEvent(new Event('input', { bubbles: true }))
    vi.advanceTimersByTime(200)
    await flush()
    expect(localSearchMock).not.toHaveBeenCalled()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('不支持按标签筛选')

    // Clear tag, switch to task tab, search offline
    document.body.querySelector<HTMLButtonElement>('[data-search-action="clear-tag"]')?.click()
    await flush()
    const tabs = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
    tabs[2]!.click() // 任务 (task)
    await flush()
    apiMock.mockRejectedValueOnce(new Error('Failed to fetch'))
    input.value = '修复'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    vi.advanceTimersByTime(200)
    await flush()
    expect(localSearchMock).not.toHaveBeenCalled()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('仅支持搜索已同步的 Markdown/HTML 文档')
  })

  it('does not trigger a duplicate search 200ms after closed-to-open transition with initialQuery and ignores Escape during IME composition', async () => {
    apiMock.mockResolvedValue(searchResp([sampleHit({ fileNodeId: 'init-1', name: '初始命中' })]))
    const { open } = mountDialog({ open: false, initialQuery: '初始' })
    await flush()
    expect(apiMock).toHaveBeenCalledTimes(0)

    open.value = true
    await flush()
    expect(apiMock).toHaveBeenCalledTimes(1)

    vi.advanceTimersByTime(300)
    await flush()
    expect(apiMock).toHaveBeenCalledTimes(1)

    const shell = document.body.querySelector<HTMLElement>('.gs-shell')!
    shell.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', isComposing: true, bubbles: true, cancelable: true }))
    await flush()
    expect(open.value).toBe(true)
  })

  it('guards WorkbenchView site preview reload against stale cross-site and duplicate same-site triggers', () => {
    const wbSrc = readFileSync(resolve(__dirname, '../WorkbenchView.vue'), 'utf8')
    expect(wbSrc).toContain('!routeReady.value || route.name !== \'sites\' || !routeSiteId || routeSiteId !== siteId.value || !selectedSite.value?.currentReleaseId')
    expect(wbSrc).toContain('if (prev && next.every((val, idx) => val === prev[idx])) return')
  })

  it('preserves site pagePath + headingPath and sanitizes buildSitePreviewUrl', () => {
    expect(resolveSearchHitRoute(sampleHit({
      type: 'site',
      siteId: 's-1',
      fileNodeId: null,
      pagePath: 'guide/intro.html',
      headingPath: '快速开始',
    }))).toEqual({
      name: 'sites',
      params: { siteId: 's-1' },
      query: { panel: 'preview', pagePath: 'guide/intro.html', heading: '快速开始' },
    })

    expect(resolveSearchHitRoute(sampleHit({
      type: 'unknown',
      siteId: 's-2',
      fileNodeId: null,
      pagePath: 'api/ref.html',
      headingPath: '端点列表',
    }))).toEqual({
      name: 'sites',
      params: { siteId: 's-2' },
      query: { panel: 'preview', pagePath: 'api/ref.html', heading: '端点列表' },
    })

    const base = '/v1/site-previews/s-1/rel-1/'
    expect(buildSitePreviewUrl(base, '/docs/设计 规范.html')).toBe('/v1/site-previews/s-1/rel-1/docs/%E8%AE%BE%E8%AE%A1%20%E8%A7%84%E8%8C%83.html')
    expect(buildSitePreviewUrl('/v1/site-previews/s-1/rel-1', 'guide/index.html')).toBe('/v1/site-previews/s-1/rel-1/guide/index.html')
    expect(buildSitePreviewUrl(base, '../secret.html')).toBe(base)
    expect(buildSitePreviewUrl(base, 'docs/%2e%2e/secret.html')).toBe(base)
    expect(buildSitePreviewUrl(base, '//evil.com/x')).toBe(base)
    expect(buildSitePreviewUrl(base, 'https://evil.com/x')).toBe(base)
    expect(buildSitePreviewUrl(base, 'javascript:alert(1)')).toBe(base)
    expect(buildSitePreviewUrl(base, 'docs/a.html?foo=1')).toBe(base)
    expect(buildSitePreviewUrl(base, 'docs/a.html#bar')).toBe(base)
    expect(buildSitePreviewUrl(base, 'docs\\a.html')).toBe(base)
  })
})
