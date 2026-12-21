import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, type Me } from '../api'
import { layoutState } from '../mobile/layout'
import { router as appRouter } from '../router'
import ProjectsTreeSidebar from '../tasks/ProjectsTreeSidebar.vue'
import type { ProjectNode } from '../tasks/projectUi'
import WorkbenchView from '../WorkbenchView.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
  raw: vi.fn(),
}))
vi.mock('../dialog', () => ({ confirmAction: vi.fn(async () => true), promptName: vi.fn(async () => null) }))
vi.mock('../SourceEditor.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../WorkspaceManager.vue', () => ({ default: { props: ['workspace'], template: '<div class="workspace-actions" />' } }))
vi.mock('../SiteManager.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../tasks/TasksWorkspaceView.vue', () => ({ default: { props: ['me'], template: '<div class="tasks-stub" />' } }))
vi.mock('../tasks/TaskFormDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../FileShareDialog.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../DiscussionPanel.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../HistoryDrawer.vue', () => ({ default: { template: '<div />' } }))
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
const apps: App[] = []
const me: Me = {
  id: 'u-1',
  displayName: '测试用户',

  defaultWorkspaceId: 'ws-1',

}
const sampleProject: ProjectNode = {
  id: 'p-1',
  parentId: null,
  name: '研发交付平台',
  description: '',
  ownerUserId: 'u-1',
  metadataVersion: 1,
  etag: '"p1"',
  myRole: 3,
  canWrite: true,
  canManage: true,
  effectiveWorkspaces: [],
  effectiveSites: [],
  webUrl: '/tasks/p-1',
}

function makePointerEvent(type: string, init: Partial<PointerEventInit> = {}): PointerEvent {
  if (typeof PointerEvent !== 'undefined') {
    return new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 1, button: 0, ...init })
  }
  const event = new MouseEvent(type, { bubbles: true, cancelable: true, button: init.button ?? 0, clientX: init.clientX ?? 0 })
  Object.defineProperty(event, 'pointerId', { value: init.pointerId ?? 1 })
  return event as unknown as PointerEvent
}

async function flush() {
  for (let i = 0; i < 4; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

describe('knowledge & tasks sidebar collapse parity and drag resize', () => {
  const originalInnerWidth = window.innerWidth
  const originalLevel = layoutState.level
  const memoryStore = new Map<string, string>()
  const storageStub = {
    getItem: (key: string) => memoryStore.get(key) ?? null,
    setItem: (key: string, value: string) => { memoryStore.set(key, String(value)) },
    removeItem: (key: string) => { memoryStore.delete(key) },
    clear: () => { memoryStore.clear() },
    key: (index: number) => Array.from(memoryStore.keys())[index] ?? null,
    get length() { return memoryStore.size },
  }

  beforeEach(() => {
    memoryStore.clear()
    Object.defineProperty(window, 'localStorage', { value: storageStub, configurable: true })
    document.body.classList.remove('sidebar-resizing')
    Object.defineProperty(window, 'innerWidth', { value: 1440, configurable: true, writable: true })
    window.dispatchEvent(new Event('resize'))
    layoutState.level = 'wide'
    mockedApi.mockReset()
    mockedApi.mockImplementation(async (path: string) => {
      if (path === '/v1/workspaces') {
        return { defaultWorkspaceId: 'ws-1', workspaces: [
          {
            id: 'ws-1',
            name: '个人空间',
            kind: 0,
            role: 3,
            isPublic: false,
            description: '',
            tags: [],
            metadataVersion: 1,
          },
        ] }
      }
      if (path.includes('/files/tree')) return { parentId: 'root-1', nodes: [] }
      if (path === '/v1/sites') return []
      return []
    })
  })

  afterEach(() => {
    for (const app of apps.splice(0)) app.unmount()
    document.body.replaceChildren()
    document.body.classList.remove('sidebar-resizing')
    memoryStore.clear()
    Object.defineProperty(window, 'innerWidth', { value: originalInnerWidth, configurable: true, writable: true })
    layoutState.level = originalLevel
  })

  it('places knowledge collapse toggle in top sidebar-head with the same icon as tasks and supports drag resize', async () => {
    // 1. Mount Tasks ProjectsTreeSidebar to capture canonical toggle SVG geometry
    const tasksHost = document.createElement('div')
    document.body.append(tasksHost)
    const tasksApp = createApp(defineComponent({
      setup() {
        return () => h(ProjectsTreeSidebar, {
          scope: 'all',
          nodes: [sampleProject],
          canCreateTopLevel: true,
          meId: me.id,
          totalOpenTaskCount: 3,
        })
      },
    }))
    tasksApp.mount(tasksHost)
    apps.push(tasksApp)
    await flush()

    const tasksToggle = tasksHost.querySelector<HTMLButtonElement>('.desktop-head button[aria-label="收起项目树"]')!
    expect(tasksToggle).not.toBeNull()
    const normalizeSvg = (svg: SVGSVGElement) =>
      svg.innerHTML.replace(/\s*data-v-[a-z0-9]+=""/g, '').replace(/\s+/g, ' ').trim()
    const tasksSvgEl = tasksToggle.querySelector('svg')!
    const tasksSvg = normalizeSvg(tasksSvgEl)

    // 2. Mount WorkbenchView on knowledge route
    const router = createRouter({ history: createMemoryHistory(), routes: appRouter.options.routes })
    await router.push('/knowledge/ws-1')
    await router.isReady()
    const kbHost = document.createElement('div')
    document.body.append(kbHost)
    const kbApp = createApp(WorkbenchView, { me })
    kbApp.use(router).mount(kbHost)
    apps.push(kbApp)
    await flush()

    const kbAside = kbHost.querySelector<HTMLElement>('aside.knowledge-sidebar')!
    expect(kbAside).not.toBeNull()
    expect(kbAside.style.width).toBe('274px')

    // Toggle button sits in top .sidebar-head (first child of aside), NOT in .file-tools
    const kbHead = kbAside.firstElementChild as HTMLElement
    expect(kbHead.classList.contains('sidebar-head')).toBe(true)
    const kbToggle = kbHead.querySelector<HTMLButtonElement>('button.sidebar-toggle-button[aria-label="收起文件面板"]')!
    expect(kbToggle).not.toBeNull()
    expect(kbToggle.getAttribute('aria-expanded')).toBe('true')
    expect(kbAside.querySelector('.file-tools [aria-label="收起文件面板"]')).toBeNull()
    const kbSvgEl = kbToggle.querySelector('svg')!
    expect(kbSvgEl.getAttribute('viewBox')).toBe(tasksSvgEl.getAttribute('viewBox'))
    expect(normalizeSvg(kbSvgEl)).toBe(tasksSvg)

    // Drag knowledge sidebar wider to 300px
    const kbResizer = kbHost.querySelector<HTMLElement>('.sidebar-resizer[aria-label="调整文件面板宽度"]')!
    expect(kbResizer).not.toBeNull()
    kbResizer.dispatchEvent(makePointerEvent('pointerdown', { clientX: 274, pointerId: 2 }))
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 300, pointerId: 2 }))
    window.dispatchEvent(makePointerEvent('pointerup', { clientX: 300, pointerId: 2 }))
    await nextTick()
    expect(kbAside.style.width).toBe('300px')
    expect(window.localStorage.getItem('cairn.sidebarWidth.knowledge')).toBe('300')

    // Collapse clears inline width, hides resizer, switches label to 展开文件面板 in same header
    kbToggle.click()
    await nextTick()
    expect(kbAside.classList.contains('sidebar-collapsed')).toBe(true)
    expect(kbAside.style.width).toBe('')
    expect(kbHost.querySelector('.sidebar-resizer')).toBeNull()
    const kbExpand = kbHead.querySelector<HTMLButtonElement>('button.sidebar-toggle-button[aria-label="展开文件面板"]')!
    expect(kbExpand).not.toBeNull()
    expect(kbExpand.getAttribute('aria-expanded')).toBe('false')

    // Expanding restores the previously dragged 300px width
    kbExpand.click()
    await nextTick()
    expect(kbAside.classList.contains('sidebar-collapsed')).toBe(false)
    expect(kbAside.style.width).toBe('300px')

    // Double click resizer resets width to 19vw
    const kbResizerAfter = kbHost.querySelector<HTMLElement>('.sidebar-resizer')!
    kbResizerAfter.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))
    await nextTick()
    expect(kbAside.style.width).toBe('274px')

    expect(window.localStorage.getItem('cairn.sidebarWidth.knowledge')).toBeNull()
    Object.defineProperty(window, 'innerWidth', { value: 1024 })
    window.dispatchEvent(new Event('resize'))
    await nextTick()
    expect(kbAside.style.width).toBe('244px')
    expect(kbAside.querySelector('.section-nav [aria-current="page"]')?.textContent).toBe('知识库')
    expect(kbAside.querySelector('[aria-label="打开快捷搜索"]')).not.toBeNull()
    expect(kbAside.querySelector('[aria-label="设置"]')).not.toBeNull()

    // Compact mode hides desktop header & resizer and removes inline width
    layoutState.level = 'compact'
    await nextTick()
    expect(kbAside.querySelector('.sidebar-head')).toBeNull()
    expect(kbHost.querySelector('.sidebar-resizer')).toBeNull()
    expect(kbAside.style.width).toBe('')
  })

  it('keeps separate task and file widths when navigating through the shared rail', async () => {
    window.localStorage.setItem('cairn.sidebarWidth.tasks', '320')
    const router = createRouter({ history: createMemoryHistory(), routes: appRouter.options.routes })
    await router.push('/tasks')
    await router.isReady()
    const host = document.createElement('div')
    document.body.append(host)
    const app = createApp(WorkbenchView, { me })
    app.use(router).mount(host)
    apps.push(app)
    await flush()

    const rail = host.querySelector<HTMLElement>('.workbench-rail')!
    expect(rail.style.width).toBe('320px')
    const separator = host.querySelector<HTMLElement>('[aria-label="调整项目树宽度"]')!
    separator.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }))
    await nextTick()
    expect(rail.style.width).toBe('336px')
    expect(window.localStorage.getItem('cairn.sidebarWidth.tasks')).toBe('336')
    rail.querySelector<HTMLButtonElement>('[aria-label="收起侧栏"]')!.click()
    await nextTick()
    expect(host.querySelector('.sidebar-resizer')).toBeNull()
    expect(rail.style.width).toBe('')
    rail.querySelector<HTMLButtonElement>('[aria-label="展开侧栏"]')!.click()
    await router.push('/knowledge/ws-1')
    await flush()
    expect(rail.style.width).toBe('274px')
    expect(window.localStorage.getItem('cairn.sidebarWidth.knowledge')).toBeNull()
    await router.push('/tasks')
    await flush()
    expect(rail.style.width).toBe('336px')
  })

  it('supports drag resizing, collapse restore, double-click reset, and compact mode on ProjectsTreeSidebar', async () => {
    const host = document.createElement('div')
    document.body.append(host)
    const app = createApp(defineComponent({
      setup() {
        return () => h(ProjectsTreeSidebar, {
          scope: 'all',
          nodes: [sampleProject],
          canCreateTopLevel: true,
          meId: me.id,
          totalOpenTaskCount: 3,
        })
      },
    }))
    app.mount(host)
    apps.push(app)
    await flush()

    const aside = host.querySelector<HTMLElement>('aside.project-sidebar')!
    const resizer = host.querySelector<HTMLElement>('.project-sidebar-resizer[aria-label="调整项目树宽度"]')!
    expect(aside.style.width).toBe('220px')
    expect(resizer).not.toBeNull()

    // Drag to 340px
    resizer.dispatchEvent(makePointerEvent('pointerdown', { clientX: 220, pointerId: 3 }))
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 340, pointerId: 3 }))
    window.dispatchEvent(makePointerEvent('pointerup', { clientX: 340, pointerId: 3 }))
    await nextTick()
    expect(aside.style.width).toBe('340px')
    expect(window.localStorage.getItem('cairn.sidebarWidth.tasks')).toBe('340')

    // Collapse clears inline width and hides resizer
    host.querySelector<HTMLButtonElement>('button[aria-label="收起项目树"]')!.click()
    await nextTick()
    expect(aside.classList.contains('collapsed')).toBe(true)
    expect(aside.style.width).toBe('')
    expect(host.querySelector('.project-sidebar-resizer')).toBeNull()

    // Expand restores 340px custom width
    host.querySelector<HTMLButtonElement>('button[aria-label="展开项目树"]')!.click()
    await nextTick()
    expect(aside.classList.contains('collapsed')).toBe(false)
    expect(aside.style.width).toBe('340px')

    // Double click resets to 220px
    host.querySelector<HTMLElement>('.project-sidebar-resizer')!.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))
    await nextTick()
    expect(aside.style.width).toBe('220px')

    // Compact mode hides resizer and clears inline width
    layoutState.level = 'compact'
    await nextTick()
    expect(host.querySelector('.project-sidebar-resizer')).toBeNull()
    expect(aside.style.width).toBe('')
  })
})
