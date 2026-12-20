import { createApp, nextTick, type App } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, raw, type Me } from '../api'
import { layoutState } from '../mobile/layout'
import { router as appRouter } from '../router'
import { confirmAction } from '../dialog'
import WorkbenchView from '../WorkbenchView.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
  raw: vi.fn(),
}))
vi.mock('../dialog', () => ({ confirmAction: vi.fn(async () => true), promptName: vi.fn(async () => null) }))
vi.mock('../SourceEditor.vue', () => ({
  default: { props: ['modelValue'], emits: ['update:modelValue'],
    template: `<textarea class="fake-source" :value="modelValue" @input="$emit('update:modelValue', $event.target.value)" />` },
}))
vi.mock('../WorkspaceManager.vue', () => ({
  default: { props: ['workspace', 'archive'], template: '<button class="test-archive" @click="archive(workspace.id)">Archive</button>' },
}))
vi.mock('../SiteManager.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../tasks/TasksWorkspaceView.vue', () => ({ default: { props: ['me'], template: '<div />' } }))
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
const sampleSites = [
  {
    id: 'site-1',
    title: '大型文档门户',
    description: '',
    tags: [],
    isPublic: true,
    currentReleaseId: 'rel-1',
    role: 3,
  },
  {
    id: 'site-2',
    title: '产品原型站',
    description: '',
    tags: [],
    isPublic: false,
    currentReleaseId: 'rel-2',
    role: 2,
  },
]

async function flush() {
  for (let i = 0; i < 6; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

async function mountAt(path: string) {
  const router = createRouter({ history: createMemoryHistory(), routes: appRouter.options.routes })
  await router.push(path)
  await router.isReady()
  const host = document.createElement('div')
  document.body.append(host)
  const app = createApp(WorkbenchView, { me })
  app.use(router).mount(host)
  apps.push(app)
  await flush()
  return { host, router }
}

function navButton(host: HTMLElement, label: string): HTMLButtonElement {
  const btn = [...host.querySelectorAll<HTMLButtonElement>('.section-nav-item')]
    .find(el => el.textContent?.trim() === label)
  if (!btn) throw new Error(`Missing nav button: ${label}`)
  return btn
}

describe('site area switching without auto-selecting a site', () => {
  const originalLevel = layoutState.level

  beforeEach(() => {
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
      if (path === '/v1/sites') return sampleSites
      if (path === '/v1/sites/site-1/preview') return { url: 'about:blank#site-1' }
      if (path === '/v1/sites/site-2/preview') return { url: 'about:blank#site-2' }
      return []
    })
  })

  afterEach(() => {
    for (const app of apps.splice(0)) app.unmount()
    document.body.replaceChildren()
    layoutState.level = originalLevel
  })

  it('keeps no site selected when switching to sites, loads only on explicit click, and does not re-select on return', async () => {
    const { host, router } = await mountAt('/knowledge/ws-1')

    // 1. Switch from knowledge to sites -> no site selected, no preview API call, no iframe
    navButton(host, '站点').click()
    await vi.waitFor(() => {
      expect(router.currentRoute.value.fullPath).toBe('/sites')
      expect(host.querySelectorAll('.site-list-item')).toHaveLength(2)
    })

    expect(host.querySelector('.site-list-item.active')).toBeNull()
    expect(host.querySelector('.site-pane iframe')).toBeNull()
    expect(host.querySelector('.site-pane')?.textContent).toContain('选择一个站点')
    expect(mockedApi.mock.calls.some(([p]) => p.includes('/preview'))).toBe(false)

    // 2. Click site-1 explicitly -> selects site-1 and loads preview
    const firstSiteBtn = host.querySelectorAll<HTMLButtonElement>('.site-list-item')[0]!
    firstSiteBtn.click()
    await vi.waitFor(() => {
      expect(router.currentRoute.value.path).toBe('/sites/site-1')
      expect(host.querySelector<HTMLIFrameElement>('.site-pane iframe')?.src).toBe('about:blank#site-1')
    })

    expect(host.querySelector('.site-list-item.active')?.textContent).toContain('大型文档门户')
    expect(mockedApi.mock.calls.filter(([p]) => p === '/v1/sites/site-1/preview')).toHaveLength(1)

    // 3. Switch back to knowledge, then switch to sites again with a delayed /v1/sites response
    navButton(host, '知识库').click()
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/knowledge/ws-1'))

    let resolveSites: ((value: unknown) => void) | undefined
    mockedApi.mockImplementation(async (path: string) => {
      if (path === '/v1/sites') return new Promise(resolve => { resolveSites = resolve })
      if (path.includes('/preview')) return { url: 'https://preview.example.test/unexpected/' }
      return []
    })

    navButton(host, '站点').click()
    await vi.waitFor(() => {
      expect(router.currentRoute.value.fullPath).toBe('/sites')
      expect(resolveSites).toBeDefined()
    })

    // Even while /v1/sites is still pending, stale site-1 iframe must NOT mount
    expect(host.querySelector('.site-pane iframe')).toBeNull()
    expect(host.querySelector('.site-list-item.active')).toBeNull()

    resolveSites?.(sampleSites)
    await flush()

    expect(router.currentRoute.value.fullPath).toBe('/sites')
    expect(host.querySelector('.site-list-item.active')).toBeNull()
    expect(host.querySelector('.site-pane iframe')).toBeNull()
    expect(mockedApi.mock.calls.filter(([p]) => p.includes('/preview'))).toHaveLength(1)
  })

  it('still opens a specific site on direct deep link and stays unselected when siteId is invalid', async () => {
    const { host, router } = await mountAt('/sites/site-2')
    await vi.waitFor(() => {
      expect(router.currentRoute.value.path).toBe('/sites/site-2')
      expect(host.querySelector<HTMLIFrameElement>('.site-pane iframe')?.src).toBe('about:blank#site-2')
    })
    expect(host.querySelector('.site-list-item.active')?.textContent).toContain('产品原型站')

    const { host: invalidHost, router: invalidRouter } = await mountAt('/sites/non-existent')
    await vi.waitFor(() => expect(invalidRouter.currentRoute.value.path).toBe('/sites'))
    expect(invalidHost.querySelector('.site-list-item.active')).toBeNull()
    expect(invalidHost.querySelector('.site-pane iframe')).toBeNull()
    expect(mockedApi.mock.calls.some(([p]) => p === '/v1/sites/site-1/preview')).toBe(false)
  })

  it('uses unified direction-neutral guidance without duplicating it in compact top bar and supports empty/unpublished states (S4)', async () => {
    // Wide layout
    const { host: wideHost } = await mountAt('/sites')
    expect(wideHost.querySelector('.site-list-head p')?.textContent?.trim()).toBe('选择站点，查看当前发布版本。')
    expect(wideHost.querySelector('.site-list-head')?.textContent).not.toContain('右侧')

    // Compact layout: single guidance copy in list head, no duplicate top bar subtitle, supports back navigation
    layoutState.level = 'compact'
    const { host: mobileHost, router: mobileRouter } = await mountAt('/sites')
    const guidanceMatches = (mobileHost.textContent ?? '').match(/选择站点[，,]?查看当前发布版本/g) ?? []
    expect(guidanceMatches).toHaveLength(1)

    const firstItem = mobileHost.querySelectorAll<HTMLButtonElement>('.site-list-item')[0]!
    firstItem.click()
    await vi.waitFor(() => expect(mobileRouter.currentRoute.value.path).toBe('/sites/site-1'))
    const backBtn = mobileHost.querySelector<HTMLButtonElement>('button[aria-label="返回站点列表"]')
    expect(backBtn).toBeTruthy()
    backBtn?.click()
    await vi.waitFor(() => expect(mobileRouter.currentRoute.value.path).toBe('/sites'))

    // Empty sites list
    mockedApi.mockImplementation(async (path: string) => {
      if (path === '/v1/workspaces') return { defaultWorkspaceId: 'ws-1', workspaces: [] }
      if (path === '/v1/sites') return []
      return []
    })
    const { host: emptyHost } = await mountAt('/sites')
    expect(emptyHost.querySelector('.site-list-empty')?.textContent).toContain('还没有站点')
  })
})

describe('Knowledge route repair and HTML delivery', () => {
  const revision = '3bcce3e6-51c4-4696-bbee-34fd47259091'
  const rawMock = vi.mocked(raw)
  const confirm = vi.mocked(confirmAction)
  let activeWorkspaces: string[]
  let ticketCalls: number
  let metaCalls: number
  let nodeKind: number

  beforeEach(() => {
    activeWorkspaces = ['ws-1', 'ws-2']
    ticketCalls = 0
    metaCalls = 0
    nodeKind = 1
    confirm.mockReset().mockResolvedValue(true)
    layoutState.level = 'wide'
    mockedApi.mockReset().mockImplementation(async (path, options) => {
      if (path === '/v1/workspaces') return { defaultWorkspaceId: 'ws-1', workspaces: activeWorkspaces.map(id =>
        ({ id, name: id, kind: 0, role: 4, description: '', tags: [], metadataVersion: 1 })) }
      if (path.endsWith('/archive') && options?.method === 'POST') {
        activeWorkspaces = activeWorkspaces.filter(id => id !== path.split('/')[3])
        return undefined
      }
      if (path.includes('/files/tree')) return { parentId: 'root', nodes: [] }
      if (path.includes('/html-preview-meta')) {
        metaCalls++
        return { revisionId: revision, recommendedChannel: 'viewer_isolated', fallbackReason: null, scanState: 'complete' }
      }
      if (path.endsWith('/html-preview-tickets')) {
        ticketCalls++
        throw new ApiError(409, 'Delivery unavailable')
      }
      if (path.includes('/index/')) return { tags: [], securityScan: { findings: [] } }
      const node = path.match(/\/nodes\/([^/]+)$/)?.[1]
      if (node) return { id: node, name: node + '.md', path: node + '.md', kind: nodeKind, parentId: 'root',
        tags: [], currentRevisionId: revision }
      return []
    })
    rawMock.mockReset().mockImplementation(async path => {
      const id = path.split('/').at(-1)!.replace('.md', '')
      return new Response('# ' + id, { headers: { 'X-Cairn-Node-Id': id, ETag: '"' + revision.replaceAll('-', '') + '"' } })
    })
  })

  afterEach(() => {
    for (const app of apps.splice(0)) app.unmount()
    document.body.replaceChildren()
  })

  it('repairs a history entry for a workspace archived after visiting it', async () => {
    const { host, router } = await mountAt('/knowledge/ws-1')
    await router.push('/knowledge/ws-2')
    await vi.waitFor(() => expect(host.querySelector('.workspace-switch-name')?.textContent).toBe('ws-2'))
    await router.push('/knowledge/ws-1')
    await router.push('/knowledge/ws-2')
    await vi.waitFor(() => expect(host.querySelector('.workspace-switch-name')?.textContent).toBe('ws-2'))
    host.querySelector<HTMLButtonElement>('.test-archive')!.click()
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/knowledge/ws-1'))
    const reachedArchived = new Promise<void>(resolve => {
      const unregister = router.afterEach(to => {
        if (to.path !== '/knowledge/ws-2') return
        unregister()
        resolve()
      })
    })
    router.go(-2)
    await reachedArchived
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/knowledge/ws-1'))
    expect(activeWorkspaces).toEqual(['ws-1'])
    expect(host.querySelector('.workspace-switch-name')?.textContent).toBe('ws-1')
  })

  it('restores the dirty file URL after canceling a route-driven workspace switch', async () => {
    const { host, router } = await mountAt('/knowledge/ws-1/file/dirty?panel=source&path=dirty.md')
    const input = await vi.waitFor(() => {
      const control = host.querySelector<HTMLTextAreaElement>('.fake-source')
      expect(control?.value).toBe('# dirty')
      return control!
    })
    input.value = 'Unsaved draft'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await nextTick()
    confirm.mockResolvedValue(false)
    await router.push('/knowledge/ws-2')
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/knowledge/ws-1/file/dirty'))
    expect(router.currentRoute.value.query.path).toBe('dirty.md')
    expect(input.value).toBe('Unsaved draft')
  })

  it('skips a queued repair after a newer route selects another file', async () => {
    const { host, router } = await mountAt('/knowledge/ws-1/file/first?panel=source&path=first.md')
    await vi.waitFor(() => expect(host.querySelector('.fake-source')).not.toBeNull())
    const originalReplace = router.replace.bind(router)
    let resume!: () => void
    const gate = new Promise<void>(resolve => { resume = resolve })
    const replace = vi.spyOn(router, 'replace').mockImplementationOnce(async () => gate)
    Array.from(host.querySelectorAll('button[role=tab]')).find(item => item.textContent?.trim() === '并排')!
      .dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await vi.waitFor(() => expect(replace).toHaveBeenCalledOnce())
    await router.push('/knowledge/archived')
    await flush()
    await router.push('/knowledge/ws-2/file/last?panel=source&path=last.md')
    replace.mockImplementation(originalReplace)
    resume()
    await vi.waitFor(() => expect(host.querySelector<HTMLTextAreaElement>('.fake-source')?.value).toBe('# last'))
    expect(router.currentRoute.value.path).toBe('/knowledge/ws-2/file/last')
    expect(replace.mock.calls).toHaveLength(1)
  })

  it('does not retry a rejected ticket when the real document preview reloads identical metadata', async () => {
    nodeKind = 2
    const { host } = await mountAt('/knowledge/ws-1/file/html?panel=preview&path=html.md')
    await vi.waitFor(() => expect(host.querySelector('.html-preview-status')?.textContent).toContain('已切换到静态安全视图'))
    expect(host.querySelector('iframe[title="文档预览"]')).not.toBeNull()
    expect(host.querySelector('iframe[title="HTML 交互预览"]')).toBeNull()
    const interactive = [...host.querySelectorAll<HTMLButtonElement>('.html-mode-tab')]
      .find(button => button.textContent?.trim() === '交互预览')
    expect(interactive?.disabled).toBe(true)
    interactive?.click()
    await flush()
    expect(ticketCalls).toBe(1)
    expect(metaCalls).toBe(2)
  })
})
