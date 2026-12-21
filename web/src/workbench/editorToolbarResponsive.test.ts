import { createApp, defineComponent, h, nextTick, ref, type App } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, raw, type Me } from '../api'
import { useContainerWidth, useHorizontalOverflow } from '../composables/useContainerMetrics'
import { layoutState } from '../mobile/layout'
import WorkbenchView from '../WorkbenchView.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
  raw: vi.fn(),
}))
vi.mock('../dialog', () => ({ confirmAction: vi.fn(async () => true), promptName: vi.fn(async () => null) }))
vi.mock('../SourceEditor.vue', () => ({
  default: defineComponent({
    props: ['modelValue'],
    emits: ['update:modelValue', 'scroll'],
    setup(props, { emit, expose }) {
      const textareaRef = ref<HTMLTextAreaElement | null>(null)
      let ratio = 0
      expose({
        getScrollRatio: () => ratio,
        scrollToRatio: (next: number) => {
          const el = textareaRef.value
          if (!el) return false
          const target = next * Math.max(0, el.scrollHeight - el.clientHeight)
          if (Math.abs(el.scrollTop - target) <= 1) return false
          ratio = next
          el.dataset.syncedRatio = String(next)
          return true
        },
      })
      return () => h('textarea', {
        ref: textareaRef,
        class: 'mock-source-editor',
        value: props.modelValue,
        onInput: (e: Event) => emit('update:modelValue', (e.target as HTMLTextAreaElement).value),
        onScroll: (e: Event) => {
          const el = e.target as HTMLTextAreaElement
          const avail = el.scrollHeight - el.clientHeight
          ratio = avail > 0 ? el.scrollTop / avail : 0
          emit('scroll', ratio)
        },
      })
    },
  }),
}))
vi.mock('../WorkspaceManager.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../SiteManager.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../ProfileCenter.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../tasks/TasksWorkspaceView.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../tasks/TaskFormDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../FileShareDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../DiscussionPanel.vue', () => ({ default: { template: '<div class="discussion-stub" />' } }))
vi.mock('../HistoryDrawer.vue', () => ({ default: { template: '<div class="history-stub" />' } }))
vi.mock('../ConflictDiffDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../preview/PreviewContentViewer.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../preview/SelectionCommentPopover.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../preview/ThreadHoverPreview.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../desktop/UnsyncedGuardDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../desktop/DesktopUpdateBanner.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../tasks/ProjectFormDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('element-plus', async () => {
  const vue = await import('vue')
  return {
    ElDialog: vue.defineComponent({
      inheritAttrs: false,
      props: ['modelValue'],
      setup(props, { slots }) {
        return () => (props.modelValue ? vue.h('div', { role: 'dialog' }, slots.default?.()) : null)
      },
    }),
    ElTree: vue.defineComponent({
      inheritAttrs: false,
      setup() {
        return () => vue.h('div', { class: 'el-tree' })
      },
    }),
  }
})

const mockedApi = vi.mocked(api)
const mockedRaw = vi.mocked(raw)
const apps: App[] = []

const me: Me = {
  id: 'u-1',
  displayName: '测试用户',

  defaultWorkspaceId: 'ws-1',

}

async function flush() {
  for (let i = 0; i < 6; i++) {
    await Promise.resolve()
    await nextTick()
  }
  await new Promise(resolve => setTimeout(resolve, 0))
  await nextTick()
}

describe('useContainerMetrics & S1 editor toolbar responsive layout', () => {
  const originalLevel = layoutState.level
  const resizeCallbacks: Array<() => void> = []
  const OriginalResizeObserver = globalThis.ResizeObserver

  beforeEach(() => {
    vi.clearAllMocks()
    resizeCallbacks.length = 0
    layoutState.level = 'medium'
    globalThis.ResizeObserver = class MockResizeObserver {
      private cb: () => void
      constructor(cb: ResizeObserverCallback) {
        this.cb = () => cb([], this as unknown as ResizeObserver)
        resizeCallbacks.push(this.cb)
      }
      observe() {}
      unobserve() {}
      disconnect() {}
    } as unknown as typeof ResizeObserver
  })

  afterEach(() => {
    while (apps.length) apps.pop()?.unmount()
    document.body.innerHTML = ''
    layoutState.level = originalLevel
    globalThis.ResizeObserver = OriginalResizeObserver
  })

  it('applies hysteresis in useContainerWidth and tracks overflow in useHorizontalOverflow', async () => {
    const widthEl = document.createElement('div')
    const scrollEl = document.createElement('div')
    let cw = 600
    let sw = 600
    let sl = 0
    Object.defineProperty(widthEl, 'clientWidth', { configurable: true, get: () => cw })
    Object.defineProperty(scrollEl, 'clientWidth', { configurable: true, get: () => 300 })
    Object.defineProperty(scrollEl, 'scrollWidth', { configurable: true, get: () => sw })
    Object.defineProperty(scrollEl, 'scrollLeft', { configurable: true, get: () => sl, set: v => { sl = v } })

    let exposed: {
      isNarrow: { value: boolean }
      measureW: () => void
      overflowing: { value: boolean }
      canScrollRight: { value: boolean }
      measureO: () => void
    } | null = null

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp(defineComponent({
      setup() {
        const wRef = ref<HTMLElement | null>(widthEl)
        const sRef = ref<HTMLElement | null>(scrollEl)
        const w = useContainerWidth(wRef, { threshold: 560, hysteresis: 12 })
        const o = useHorizontalOverflow(sRef)
        exposed = {
          isNarrow: w.isNarrow,
          measureW: w.measure,
          overflowing: o.overflowing,
          canScrollRight: o.canScrollRight,
          measureO: o.measure,
        }
        return () => h('div')
      },
    }))
    apps.push(app)
    app.mount(host)
    await flush()

    expect(exposed!.isNarrow.value).toBe(false)
    cw = 550
    exposed!.measureW()
    expect(exposed!.isNarrow.value).toBe(true)

    // Still inside hysteresis band (560..571) -> stays narrow
    cw = 568
    exposed!.measureW()
    expect(exposed!.isNarrow.value).toBe(true)

    cw = 572
    exposed!.measureW()
    expect(exposed!.isNarrow.value).toBe(false)

    // Horizontal overflow tracking
    expect(exposed!.overflowing.value).toBe(true)
    expect(exposed!.canScrollRight.value).toBe(true)
    sw = 300
    exposed!.measureO()
    expect(exposed!.overflowing.value).toBe(false)
    expect(exposed!.canScrollRight.value).toBe(false)
  })

  it('keeps mode tabs accessible, collapses secondary tools into 更多工具 on narrow toolbar, and preserves unsaved edits', async () => {
    mockedApi.mockImplementation(async (path: string) => {
      if (path === '/v1/workspaces') {
        return { defaultWorkspaceId: 'ws-1', workspaces: [{ id: 'ws-1', name: '开发文档', isPersonal: false, role: 3, metadataVersion: 1 }] } as never
      }
      if (path.includes('/files/tree')) {
        return {
          workspaceId: 'ws-1',
          treeVersion: 1,
          nodes: [
            { id: 'doc-1', parentId: null, name: 'spec.md', kind: 1, hasChildren: false, currentRevisionId: 'rev-1' },
          ],
        } as never
      }
      if (path === '/v1/workspaces/ws-1/files/nodes/doc-1') {
        return {
          id: 'doc-1',
          parentId: null,
          path: 'spec.md',
          name: 'spec.md',
          kind: 1,
          hasChildren: false,
          currentRevisionId: 'rev-1',
          treeVersion: 1,
          tags: [],
          description: '',
        } as never
      }
      if (path.includes('/files/doc-1/revisions')) {
        return { items: [{ id: 'rev-1', revisionNumber: 1, isCurrent: true }], currentRevisionNumber: 1 } as never
      }
      if (path.includes('/index')) {
        return { summary: '', tags: [], securityFindings: [] } as never
      }
      if (path.includes('/discussions')) return [] as never
      if (path.includes('/security')) return null as never
      return [] as never
    })

    mockedRaw.mockImplementation(async (path: string) => {
      if (path.includes('/content')) {
        return new Response('# 标题\n正文', {
          status: 200,
          headers: { ETag: '"rev-1"', 'Content-Type': 'text/markdown; charset=utf-8' },
        })
      }
      return new Response('{}', {
        status: 200,
        headers: { ETag: '"rev-1"', 'X-Cairn-Node-Id': 'doc-1' },
      })
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/knowledge/:workspaceId/file/:fileId', name: 'file', component: { template: '<div />' } },
        { path: '/knowledge/:workspaceId?', name: 'knowledge', component: { template: '<div />' } },
        { path: '/tasks/:projectId?', name: 'tasks', component: { template: '<div />' } },
        { path: '/sites/:siteId?', name: 'sites', component: { template: '<div />' } },
        { path: '/settings/:tab?', name: 'settings', component: { template: '<div />' } },
        { path: '/profile', name: 'profile', component: { template: '<div />' } },
        { path: '/profile/devices', name: 'profileDevices', component: { template: '<div />' } },
      ],
    })
    await router.push('/knowledge/ws-1/file/doc-1?path=spec.md')
    await router.isReady()

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp(defineComponent({
      setup() {
        return () => h(WorkbenchView, { me })
      },
    }))
    app.use(router)
    apps.push(app)
    app.mount(host)
    await flush()

    const toolbar = host.querySelector('.editor-toolbar') as HTMLElement
    expect(toolbar).toBeTruthy()
    const file = toolbar.querySelector<HTMLButtonElement>('.file-title')!
    expect(file.textContent).toContain('spec.md')
    file.click()
    await flush()
    expect(file.getAttribute('aria-expanded')).toBe('true')
    expect(toolbar.querySelector('.index-status')?.textContent).toContain('索引')
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flush()
    expect(document.activeElement).toBe(file)
    expect(toolbar.querySelector('.index-status')).toBeNull()
    const edit = Array.from(toolbar.querySelectorAll('button')).find(b => b.textContent?.trim() === '编辑')!
    expect(edit).toBeTruthy()
    expect(toolbar.querySelector('.desktop-tabs')).toBeNull()
    edit.click()
    await flush()
    const tablist = toolbar.querySelector('.desktop-tabs[role="tablist"]')
    expect(tablist).toBeTruthy()
    const tabs = Array.from(toolbar.querySelectorAll('.desktop-tabs button[role="tab"]')) as HTMLButtonElement[]
    expect(tabs.map(b => b.textContent?.trim())).toEqual(['源码', '预览', '并排'])

    // Switch to split mode and verify bidirectional synchronized scrolling with preview iframe
    tabs[2].click()
    await flush()
    expect(tabs[2].getAttribute('aria-selected')).toBe('true')

    const editor = host.querySelector('.mock-source-editor') as HTMLTextAreaElement
    expect(editor).toBeTruthy()
    const previewIframe = host.querySelector<HTMLIFrameElement>('.preview-area iframe')!
    const previewDoc = document.implementation.createHTMLDocument('preview')
    const previewScroller = previewDoc.documentElement
    let previewScrollTop = 0
    Object.defineProperty(previewScroller, 'scrollHeight', { configurable: true, value: 1000 })
    Object.defineProperty(previewScroller, 'clientHeight', { configurable: true, value: 200 })
    Object.defineProperty(previewScroller, 'scrollTop', {
      configurable: true,
      get: () => previewScrollTop,
      set: (value: number) => { previewScrollTop = value },
    })
    Object.defineProperty(previewDoc, 'scrollingElement', { configurable: true, value: previewScroller })
    Object.defineProperty(previewIframe, 'contentDocument', { configurable: true, value: previewDoc })
    previewIframe.dispatchEvent(new Event('load'))
    await flush()

    let editorScrollTop = 0
    Object.defineProperty(editor, 'scrollHeight', { configurable: true, value: 1000 })
    Object.defineProperty(editor, 'clientHeight', { configurable: true, value: 200 })
    Object.defineProperty(editor, 'scrollTop', {
      configurable: true,
      get: () => editorScrollTop,
      set: (value: number) => { editorScrollTop = value },
    })
    editor.scrollTop = 400
    editor.dispatchEvent(new Event('scroll'))
    expect(previewScroller.scrollTop).toBe(400)

    // Programmatic preview echo is suppressed while source leads
    previewScroller.scrollTop = 380
    previewDoc.dispatchEvent(new Event('scroll'))
    expect(editor.dataset.syncedRatio).toBeUndefined()
    await new Promise(resolve => setTimeout(resolve, 140))

    // After release timeout, scrolling preview syncs back to source editor
    previewScroller.scrollTop = 600
    previewDoc.dispatchEvent(new Event('scroll'))
    expect(editor.dataset.syncedRatio).toBe('0.75')

    editor.value = '# 标题\n未保存改动'
    editor.dispatchEvent(new Event('input'))
    await flush()
    expect(toolbar.querySelector('.unsaved-label')?.textContent).toContain('未保存')

    // Simulate narrow toolbar (460px, e.g. 761px viewport with 300px file panel)
    let toolbarWidth = 460
    Object.defineProperty(toolbar, 'clientWidth', { configurable: true, get: () => toolbarWidth })
    resizeCallbacks.forEach(cb => cb())
    await flush()

    expect(toolbar.classList.contains('is-narrow')).toBe(true)
    const moreBtn = toolbar.querySelector('.toolbar-more-btn') as HTMLButtonElement
    expect(moreBtn).toBeTruthy()
    expect(toolbar.querySelector('.save-icon-button')).toBeTruthy()
    expect((toolbar.querySelector('.save-icon-button') as HTMLButtonElement).disabled).toBe(false)
    // Unsaved edits preserved across toolbar compaction
    expect((host.querySelector('.mock-source-editor') as HTMLTextAreaElement).value).toBe('# 标题\n未保存改动')

    // Open 更多工具, enable 深色预览, confirm active dot indicator appears
    moreBtn.click()
    await flush()
    const darkItem = Array.from(toolbar.querySelectorAll('.toolbar-more-item')).find(el =>
      el.textContent?.includes('深色预览'),
    ) as HTMLButtonElement
    expect(darkItem).toBeTruthy()
    darkItem.click()
    await flush()
    expect(toolbar.querySelector('.toolbar-more-dot')).toBeTruthy()

    // Open again and press Escape -> closes and restores focus to trigger
    moreBtn.click()
    await flush()
    expect(toolbar.querySelector('.toolbar-more-menu')).toBeTruthy()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(toolbar.querySelector('.toolbar-more-menu')).toBeNull()
    expect(document.activeElement).toBe(moreBtn)

    // A resize keeps the toggle and the existing editor buffer.
    toolbarWidth = 620
    resizeCallbacks.forEach(cb => cb())
    await flush()
    expect(toolbar.classList.contains('is-narrow')).toBe(false)
    moreBtn.click()
    await flush()
    const darkToggle = Array.from(toolbar.querySelectorAll('.toolbar-more-item')).find(el => el.textContent?.includes('深色预览'))
    expect(darkToggle?.getAttribute('aria-pressed')).toBe('true')
    expect(editor.value).toBe('# 标题\n未保存改动')
    moreBtn.click()
    const modal = document.body.appendChild(document.createElement('div'))
    modal.setAttribute('aria-modal', 'true')
    const height = vi.spyOn(modal, 'offsetHeight', 'get').mockReturnValue(200)
    const save = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 's', ctrlKey: true, cancelable: true }))
    const writes = () => mockedRaw.mock.calls.filter(([, init]) => init?.method === 'PUT').length
    expect(save()).toBe(true)
    expect(writes()).toBe(0)
    height.mockRestore()
    expect(save()).toBe(false)
    expect(writes()).toBe(1)
    await flush()
  })
})

describe('Workbench canonical path-reuse retry (SOL-R3-04/SOL-R3-05)', () => {
  const originalLevel = layoutState.level
  afterEach(() => {
    while (apps.length) apps.pop()?.unmount()
    document.body.innerHTML = ''
    layoutState.level = originalLevel
    vi.clearAllMocks()
  })

  it('writes the path resolved by the authoritative retry into the URL, not the stale hint', async () => {
    layoutState.level = 'medium'
    mockedApi.mockImplementation(async (path: string, options?: { networkOnly?: boolean }) => {
      if (path === '/v1/workspaces') {
        return { defaultWorkspaceId: 'ws-1', workspaces: [{ id: 'ws-1', name: '开发文档', isPersonal: false, role: 3, metadataVersion: 1 }] } as never
      }
      if (path.includes('/files/tree')) {
        return { parentId: 'root', nodes: [] } as never
      }
      if (path.endsWith('/files/nodes/node-a')) {
        // First lookup still reports the hinted path; the authoritative network-only lookup
        // resolves the intended node at its new canonical path.
        const canonical = options?.networkOnly === true
        return {
          id: 'node-a', parentId: 'root', path: canonical ? 'new/path.md' : 'old/path.md',
          name: 'manual.md', kind: 1, isLeaf: true, currentRevisionId: 'rev-a', tags: [],
          treeVersion: 1, description: '',
        } as never
      }
      if (path.includes('/index')) return { summary: '', tags: [], securityFindings: [] } as never
      if (path.includes('/revisions')) return { items: [], currentRevisionNumber: 1 } as never
      if (path.includes('/security')) return null as never
      return [] as never
    })
    mockedRaw.mockImplementation(async (path: string) => {
      if (path.includes('new/path.md')) {
        return new Response('# intended node', {
          status: 200,
          headers: { ETag: '"v-a"', 'X-Cairn-Node-Id': 'node-a', 'Content-Type': 'text/markdown' },
        })
      }
      // The old path was reused by another node with a local/pending revision (desktop cache case).
      return new Response('# replacement node', {
        status: 200,
        headers: { ETag: '"v-b"', 'X-Cairn-Node-Id': 'node-b', 'Content-Type': 'text/markdown' },
      })
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/knowledge/:workspaceId/file/:fileId', name: 'file', component: { template: '<div />' } },
        { path: '/knowledge/:workspaceId?', name: 'knowledge', component: { template: '<div />' } },
        { path: '/tasks/:projectId?', name: 'tasks', component: { template: '<div />' } },
        { path: '/sites/:siteId?', name: 'sites', component: { template: '<div />' } },
        { path: '/settings/:tab?', name: 'settings', component: { template: '<div />' } },
        { path: '/profile', name: 'profile', component: { template: '<div />' } },
        { path: '/profile/devices', name: 'profileDevices', component: { template: '<div />' } },
      ],
    })
    await router.push('/knowledge/ws-1/file/node-a?path=old/path.md')
    await router.isReady()

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp(defineComponent({
      setup() {
        return () => h(WorkbenchView, { me })
      },
    }))
    app.use(router)
    apps.push(app)
    app.mount(host)

    await vi.waitFor(() => expect(router.currentRoute.value.query.path).toBe('new/path.md'))
    expect(mockedRaw.mock.calls.some(([path, init]) =>
      String(path).includes('new/path.md') && (init as { networkOnly?: boolean } | undefined)?.networkOnly === true,
    )).toBe(true)
    // The replacement node's body/ETag must never be bound to the requested node ID.
    expect(host.textContent).not.toContain('replacement node')
  })
})
