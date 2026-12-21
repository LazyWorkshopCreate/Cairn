import { createApp, nextTick, type App } from 'vue'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, raw, type Me } from '../api'
import { layoutState } from '../mobile/layout'
import { router as workbenchRouter } from '../router'
import TasksWorkspaceView from './TasksWorkspaceView.vue'
import TaskReleasePicker from './TaskReleasePicker.vue'
import { createProjectTreeReader, projectTreeReaderKey } from './projectTreeReader'

vi.mock('../api', async original => ({ ...await original<typeof import('../api')>(), raw: vi.fn(), api: vi.fn() }))
vi.mock('./TaskPanel.vue', () => ({ default: {
  props: ['detail', 'scope', 'overlayOnly', 'detailRevision', 'taskVerification', 'status', 'statusCounts'], emits: ['open-task', 'close-task', 'open-release', 'tasks-changed'],
  data: () => ({ query: '', draft: '' }),
  methods: { showStatus() {} },
  template: `<section :data-selected-status="status"><input v-if="!overlayOnly" v-model="query" aria-label="任务筛选">
    <button v-if="!overlayOnly" @click="$emit('tasks-changed')">模拟任务变更</button>
    <input v-if="detail" v-model="draft" aria-label="待保存的编辑"><output v-if="detail" aria-label="详情可见性版本">{{detailRevision}}</output>
    <output v-if="detail" aria-label="任务复核次数">{{taskVerification}}</output>
    <button v-if="detail" @click="$emit('open-release', detail.projectId, detail.taskId, detail.taskId)">查看关联发布</button>
    <button v-if="detail" @click="$emit('close-task')">关闭任务</button></section>`
} }))
vi.mock('./ReleaseLedgerView.vue', () => ({ default: {
  props: ['detail', 'overlayOnly'], emits: ['close-release', 'open-task'],
  template: `<button v-if="detail" @click="$emit('open-task', detail.projectId, detail.releaseId)">回到关联任务</button>
    <button v-if="detail" @click="$emit('close-release')">关闭发布</button>`
} }))

vi.mock('./AnalyticsPanel.vue', () => ({ default: {
  props: ['writable', 'permissionRevision'], emits: ['navigate', 'permission-error'],
  data: () => ({ draft: '' }),
  template: '<section><input v-model="draft" :readonly="!writable" aria-label="报表草稿"><output>{{permissionRevision}}</output></section>'
} }))

const project = '10000000-0000-4000-8000-000000000001'
const child = '10000000-0000-4000-8000-000000000002'
const id = '20000000-0000-4000-8000-000000000003'
const me: Me = { id: 'u-1', displayName: 'LocalOwner', defaultWorkspaceId: 'ws-1' }
const node = (key: string, name: string, parentId: string | null) => ({
  id: key, name, parentId, effectiveWorkspaces: [], effectiveSites: [], canWrite: true, canManage: false, myRole: 2
})
const fullTree = { canCreateTopLevel: false, nodes: [node(project, '交易平台', null), node(child, '结算组', project)] }
let app: App | undefined
let router: Router
let host: HTMLElement
function serveTree(tree: unknown, tag?: string) {
  vi.mocked(raw).mockImplementation(async () => new Response(JSON.stringify(tree), {
    headers: tag ? { ETag: tag } : undefined,
  }))
}
async function mount(path: string, tag?: string, reader?: ReturnType<typeof createProjectTreeReader>,
  onMobileActionsReady?: (element: HTMLElement | null) => void) {
  serveTree(fullTree, tag)
  router = createRouter({ history: createMemoryHistory(), routes: workbenchRouter.options.routes })
  await router.push(path)
  await router.isReady()
  host = document.createElement('div')
  document.body.append(host)
  app = createApp(TasksWorkspaceView, { me, onMobileActionsReady })
  if (reader) app.provide(projectTreeReaderKey, reader)
  app.use(router).mount(host)
  await vi.waitFor(() => expect(host.querySelector('h1')).not.toBeNull())
}
afterEach(() => { app?.unmount(); host?.remove(); vi.clearAllMocks() })

describe('project view context', () => {
  it('moves one project tree between the shared rail and compact project switcher while preserving workflow filters', async () => {
    const rail = document.createElement('div')
    rail.id = 'module-navigation'
    document.body.append(rail)
    const originalLayout = layoutState.level
    const onReady = vi.fn()
    try {
      vi.mocked(api).mockResolvedValueOnce({ bucketMode: 'workflow', buckets: [
        { status: 'review', statusName: '复核中', statusCategory: 'in_progress', totalCount: 27, items: [] },
      ] })
      await mount('/tasks/' + project, undefined, undefined, onReady)
      await vi.waitFor(() => expect(rail.querySelector('.context-row')?.textContent).toContain('复核中'))
      const tree = rail.querySelector('.project-sidebar')!
      expect(document.querySelectorAll('.project-sidebar')).toHaveLength(1)
      expect(tree.querySelector('.project-sidebar-resizer')).toBeNull()
      expect(onReady).toHaveBeenCalledWith(host.querySelector('#task-mobile-actions'))
      const filter = rail.querySelector<HTMLButtonElement>('button.context-row')!
      expect(filter.textContent).toContain('27')
      filter.click()
      await nextTick()
      expect(host.querySelector('[data-selected-status]')?.getAttribute('data-selected-status')).toBe('review')
      expect(filter.getAttribute('aria-pressed')).toBe('true')
      layoutState.level = 'compact'
      await nextTick()
      expect(rail.querySelector('.project-sidebar')).toBeNull()
      expect(host.querySelector('.project-sidebar')).toBe(tree)
      const trigger = host.querySelector<HTMLButtonElement>('.switcher')!
      trigger.click()
      await nextTick()
      expect(trigger.getAttribute('aria-expanded')).toBe('true')
      trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
      await nextTick()
      expect(trigger.getAttribute('aria-expanded')).toBe('false')
      expect(document.activeElement).toBe(trigger)
      layoutState.level = 'medium'
      await nextTick()
      expect(rail.querySelector('.project-sidebar')).toBe(tree)
      expect(rail.querySelector('.context-row')?.getAttribute('aria-pressed')).toBe('true')
      expect(api).toHaveBeenCalledTimes(1)
      app?.unmount()
      app = undefined
      expect(onReady).toHaveBeenLastCalledWith(null)
      expect(rail.querySelector('.project-sidebar')).toBeNull()
    } finally {
      rail.remove()
      layoutState.level = originalLayout
    }
  })

  it('ignores late status counts after switching projects and keeps mixed-workflow summaries non-interactive', async () => {
    const rail = document.createElement('div')
    rail.id = 'module-navigation'
    document.body.append(rail)
    try {
      let release!: (value: unknown) => void
      vi.mocked(api)
        .mockImplementationOnce(async () => new Promise(resolve => { release = resolve }))
        .mockResolvedValueOnce({ bucketMode: 'category', buckets: [
          { status: 'done', statusCategory: 'done', totalCount: 4 },
        ] })
      await mount('/tasks/' + project)
      await router.push('/tasks/' + child)
      await vi.waitFor(() => expect(rail.textContent).toContain('跨工作流按状态类别汇总'))
      expect(vi.mocked(api).mock.calls[0]![1]?.signal?.aborted).toBe(true)
      release({ buckets: [{ status: 'review', statusName: '过期汇总', totalCount: 99 }] })
      await nextTick()
      await nextTick()
      expect(rail.textContent).not.toContain('过期汇总')
      expect(rail.querySelector('button.context-row')).toBeNull()
      expect(rail.querySelector('div.context-row')?.textContent).toContain('已完成')
    } finally {
      rail.remove()
    }
  })

  it('revalidates the project tree when returning to tasks in the same workbench', async () => {
    const tag = 'W/"project-tree"'
    const reader = createProjectTreeReader()
    await mount('/tasks/' + project, tag, reader)
    app?.unmount()
    host.remove()

    vi.mocked(raw).mockResolvedValueOnce(new Response(null, { status: 304 }))
    await mount('/tasks/' + project, undefined, reader)
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: { 'If-None-Match': tag } })
    expect(host.querySelector('h1')?.textContent).toBe('交易平台')
  })

  it('does not reuse a late project-tree response after the session is cleared', async () => {
    const reader = createProjectTreeReader()
    let resolveOld!: (response: Response) => void
    vi.mocked(raw).mockReturnValueOnce(new Promise(resolve => { resolveOld = resolve }))
    const original = reader.read()
    reader.clear()
    serveTree(fullTree, 'W/"new-session"')
    await reader.read()
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: undefined })

    resolveOld(new Response(JSON.stringify({ nodes: [] }), { headers: { ETag: 'W/"old-session"' } }))
    await expect(original).rejects.toMatchObject({ status: 401 })
    vi.mocked(raw).mockResolvedValueOnce(new Response(null, { status: 304 }))
    expect((await reader.read())()).toEqual(fullTree)
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', {
      networkOnly: true, headers: { 'If-None-Match': 'W/"new-session"' },
    })
  })

  it.each([200, 304])('does not return a late %s to a reader after another view verifies narrower access', async (status) => {
    const reader = createProjectTreeReader()
    serveTree(fullTree, 'W/"original-access"')
    await reader.read()
    let resolveEarlier!: (response: Response) => void
    vi.mocked(raw).mockReturnValueOnce(new Promise(resolve => { resolveEarlier = resolve }))
    const earlier = reader.read()

    const permittedTree = { ...fullTree, nodes: [fullTree.nodes[0]] }
    serveTree(permittedTree, 'W/"narrower-access"')
    expect((await reader.read())()).toEqual(permittedTree)
    resolveEarlier(new Response(status === 304 ? null : JSON.stringify(fullTree), {
      status, headers: { ETag: 'W/"original-access"' },
    }))
    expect((await earlier)()).toEqual(permittedTree)
  })

  it('clears the shared validator and invalidates an authorized read pending when denial arrives', async () => {
    const reader = createProjectTreeReader()
    serveTree(fullTree, 'W/"original-access"')
    await reader.read()
    let resolveDenied!: (response: Response) => void
    let resolvePending!: (response: Response) => void
    vi.mocked(raw).mockReturnValueOnce(new Promise(resolve => { resolveDenied = resolve }))
    vi.mocked(raw).mockReturnValueOnce(new Promise(resolve => { resolvePending = resolve }))
    const denied = reader.read()
    const pending = reader.read()
    resolveDenied(new Response(null, { status: 403 }))
    await expect(denied).rejects.toMatchObject({ status: 403 })
    resolvePending(new Response(null, { status: 304 }))
    await expect(pending).rejects.toMatchObject({ status: 401 })
    await reader.read()
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: undefined })
  })

  it('checks the session when a view consumes an older read that followed a newer request', async () => {
    const reader = createProjectTreeReader()
    serveTree(fullTree, 'W/"current-access"')
    await reader.read()
    let resolveEarlier!: (response: Response) => void
    vi.mocked(raw).mockReturnValueOnce(new Promise(resolve => { resolveEarlier = resolve }))
    const earlier = reader.read()
    await reader.read()
    resolveEarlier(new Response(null, { status: 304 }))
    const confirmed = await earlier
    reader.clear()
    expect(confirmed).toThrow('登录状态已变化，请重新读取项目。')
  })

  it('preserves an open draft after a network error and keeps filters across tabs', async () => {
    await mount('/tasks/' + project)
    const filter = host.querySelector<HTMLInputElement>('[aria-label="任务筛选"]')!
    filter.value = '交付'
    filter.dispatchEvent(new Event('input'))
    await router.push({ path: '/tasks/' + project, query: { task: id, taskProject: child } })
    await nextTick()
    const draft = host.querySelector<HTMLInputElement>('[aria-label="待保存的编辑"]')!
    draft.value = '待确认的发布说明'
    draft.dispatchEvent(new Event('input'))
    vi.mocked(raw).mockRejectedValueOnce(new TypeError('network unavailable'))
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('保留本次编辑'))
    expect(host.querySelector('[aria-label="任务筛选"]')).toBe(filter)
    expect(host.querySelector('[aria-label="待保存的编辑"]')).toBe(draft)
    expect(draft.value).toBe('待确认的发布说明')
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('[role="alert"]')).toBeNull())
    await router.push('/tasks/' + project + '/releases')
    await router.push('/tasks/' + project)
    await nextTick()
    expect(host.querySelector<HTMLInputElement>('[aria-label="任务筛选"]')?.value).toBe('交付')
  })
  it('validates an unchanged tree while rechecking the open task and discards its validator after denial', async () => {
    const tag = 'W/"project-tree"'
    await mount('/tasks/' + project, tag)
    await router.push({ path: '/tasks/' + project, query: { task: id, taskProject: child } })
    await nextTick()
    const draft = host.querySelector<HTMLInputElement>('[aria-label="待保存的编辑"]')!
    draft.value = '本次编辑'
    draft.dispatchEvent(new Event('input'))

    vi.mocked(raw).mockResolvedValueOnce(new Response(null, { status: 304 }))
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('[aria-label="任务复核次数"]')?.textContent).toBe('1'))
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: { 'If-None-Match': tag } })
    expect(host.querySelector('[aria-label="待保存的编辑"]')).toBe(draft)
    expect(draft.value).toBe('本次编辑')

    vi.mocked(raw).mockResolvedValueOnce(new Response(null, { status: 403 }))
    window.dispatchEvent(new Event('online'))
    await vi.waitFor(() => expect(host.querySelector('[aria-label="待保存的编辑"]')).toBeNull())
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: { 'If-None-Match': tag } })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('h1')?.textContent).toBe('交易平台'))
    expect(raw).toHaveBeenLastCalledWith('/v1/projects/tree', { networkOnly: true, headers: undefined })
  })
  it('keeps the parent and filter draft through child task and release overlays', async () => {
    await mount('/tasks/' + project)
    const filter = host.querySelector<HTMLInputElement>('[aria-label="任务筛选"]')!
    filter.value = '会后跟进'
    filter.dispatchEvent(new Event('input'))
    for (const kind of ['task', 'release']) {
      await router.push({ path: '/tasks/' + project, query: { [kind]: id, [kind + 'Project']: child, q: 'existing' } })
      await nextTick()
      expect(host.querySelector('h1')?.textContent).toBe('交易平台')
      const close = Array.from(host.querySelectorAll('button')).find(b => b.textContent === (kind === 'task' ? '关闭任务' : '关闭发布'))!
      close.click()
      await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/tasks/' + project + '?q=existing'))
      expect(host.querySelector('[aria-label="任务筛选"]')).toBe(filter)
      expect(filter.value).toBe('会后跟进')
    }
  })

  it.each(['reports', 'dashboards'])('keeps the open %s through related dialogs and cleanup', async (kind) => {
    const path = '/tasks/' + project + '/analytics/' + kind + '/' + id
    await mount(path + '?period=week')
    const draft = host.querySelector<HTMLInputElement>('[aria-label="报表草稿"]')!
    draft.value = '本周分析'
    draft.dispatchEvent(new Event('input'))
    const open = { period: 'week', task: id, taskProject: child }
    await router.push({ path, query: open })

    async function clickAndCheck(text: string, query: Record<string, string>) {
      const button = Array.from(host.querySelectorAll('button')).find(item => item.textContent === text)
      expect(button, text).toBeDefined()
      button!.click()
      await vi.waitFor(() => expect(router.currentRoute.value.query).toEqual(query))
      expect(router.currentRoute.value.path).toBe(path)
      expect(host.querySelector('[aria-label="报表草稿"]')).toBe(draft)
      expect(draft.value).toBe('本周分析')
    }

    await clickAndCheck('查看关联发布', { period: 'week', release: id, releaseProject: child, result: id })
    await clickAndCheck('回到关联任务', open)
    await clickAndCheck('查看关联发布', { period: 'week', release: id, releaseProject: child, result: id })
    await clickAndCheck('关闭发布', { period: 'week' })
    await router.push({ path, query: open })
    await clickAndCheck('关闭任务', { period: 'week' })
  })

  it('keeps the analytics draft on an unrelated tree update and narrows access after online recovery', async () => {
    const sibling = node(id, '并行项目', null)
    await mount('/tasks/' + project + '/analytics')
    const draft = host.querySelector<HTMLInputElement>('[aria-label="报表草稿"]')!
    draft.value = '项目周报'
    draft.dispatchEvent(new Event('input'))
    serveTree({ canCreateTopLevel: false, nodes: [...fullTree.nodes, { ...sibling, name: '新名称' }] })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.textContent).toContain('新名称'))
    expect(host.querySelector('[aria-label="报表草稿"]')).toBe(draft)
    expect(draft.value).toBe('项目周报')
    expect(host.querySelector('output')?.textContent).toBe('0')

    serveTree({ canCreateTopLevel: false,
      nodes: [{ ...fullTree.nodes[0], canWrite: false, myRole: 1 }, fullTree.nodes[1]] })
    window.dispatchEvent(new Event('online'))
    await vi.waitFor(() => expect(draft.readOnly).toBe(true))
    expect(host.querySelector('output')?.textContent).toBe('1')
    expect(draft.value).toBe('项目周报')

    serveTree({ canCreateTopLevel: false, nodes: [] })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('不可访问'))
    expect(host.querySelector('[aria-label="报表草稿"]')).toBeNull()
  })

  it('rechecks the open task when a linked workspace loses visibility without changing the project role', async () => {
    await mount('/tasks/' + project)
    const resource = { id, name: '可读纪要', accessible: true }
    serveTree({ ...fullTree, nodes: [{ ...fullTree.nodes[0], effectiveWorkspaces: [resource] }, fullTree.nodes[1]] })
    await router.push({ path: '/tasks/' + project, query: { task: id, taskProject: project } })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.textContent).toContain('可读纪要'))
    const draft = host.querySelector<HTMLInputElement>('[aria-label="待保存的编辑"]')!
    draft.value = '需保留的草稿'
    draft.dispatchEvent(new Event('input'))
    serveTree({ ...fullTree, nodes: [{ ...fullTree.nodes[0], effectiveWorkspaces: [{ id: null, name: null, accessible: false }] }, fullTree.nodes[1]] })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.textContent).toContain('受限知识库'))
    expect(host.querySelector('[aria-label="详情可见性版本"]')?.textContent).toBe('1')
    expect(draft.value).toBe('需保留的草稿')
  })

  it('opens a cold detail link at its project, then hides the project when access is revoked', async () => {
    await mount('/tasks/' + child + '/releases/' + id)
    expect(host.querySelector('h1')?.textContent).toBe('结算组')
    const close = Array.from(host.querySelectorAll('button')).find(b => b.textContent === '关闭发布')!
    close.click()
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/tasks/' + child + '/releases'))
    serveTree({ canCreateTopLevel: false, nodes: [fullTree.nodes[0]] })
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('不可访问'))
    expect(host.textContent).not.toContain('结算组')
  })

  it('TV2-3: renders project tree openTaskCount badges and refreshes tree counts on tasks-changed', async () => {
    const countedTree = {
      canCreateTopLevel: true,
      totalOpenTaskCount: 12,
      nodes: [
        { ...node(project, '交易平台', null), openTaskCount: 12 },
        { ...node(child, '结算组', project), openTaskCount: 7 },
      ],
    }
    serveTree(countedTree)
    router = createRouter({ history: createMemoryHistory(), routes: workbenchRouter.options.routes })
    await router.push('/tasks/' + child)
    await router.isReady()
    host = document.createElement('div')
    document.body.append(host)
    app = createApp(TasksWorkspaceView, { me })
    app.use(router).mount(host)
    await vi.waitFor(() => expect(host.querySelector('h1')?.textContent).toBe('结算组'))

    expect(host.querySelector('.root-row .row-count')?.textContent?.trim()).toBe('12')
    const counts = Array.from(host.querySelectorAll('.node .row-count')).map(el => el.textContent?.trim())
    expect(counts).toEqual(['12', '7'])
    expect(host.querySelector('.task-tab .tab-badge')?.textContent?.trim()).toBe('7')

    const updatedTree = {
      ...countedTree,
      totalOpenTaskCount: 11,
      nodes: [
        { ...node(project, '交易平台', null), openTaskCount: 11 },
        { ...node(child, '结算组', project), openTaskCount: 6 },
      ],
    }
    serveTree(updatedTree)
    const mutateBtn = Array.from(host.querySelectorAll('button')).find(b => b.textContent === '模拟任务变更')!
    mutateBtn.click()
    await vi.waitFor(() => expect(host.querySelector('.task-tab .tab-badge')?.textContent?.trim()).toBe('6'))
    expect(host.querySelector('.root-row .row-count')?.textContent?.trim()).toBe('11')
  })

  it('S7: renders zero-permission directory node lock, readonly ancestor breadcrumb, placeholder CTA, and excludes myRole=0 from TaskReleasePicker', async () => {
    const dirParent = {
      ...node(project, '集团总控台', null),
      myRole: 0,
      canWrite: false,
      canManage: false,
      isNameOnly: true,
      canCreateChild: true,
      openTaskCount: null,
      etag: '',
      metadataVersion: 0,
    }
    const readableChild = {
      ...node(child, '研发一部', project),
      myRole: 2,
      canWrite: true,
      canManage: false,
      canCreateChild: true,
      openTaskCount: 3,
    }
    const dirTree = {
      canCreateTopLevel: false,
      canBrowseDirectory: true,
      totalOpenTaskCount: 3,
      nodes: [dirParent, readableChild],
    }

    // 1. Navigating to readable child renders non-clickable breadcrumb for zero-permission ancestor
    await mount('/tasks/' + child)
    serveTree(dirTree)
    window.dispatchEvent(new Event('focus'))
    await vi.waitFor(() => expect(host.querySelector('h1')?.textContent).toBe('研发一部'))
    const readonlyBreadcrumb = host.querySelector('.project-path .path-node-readonly')
    expect(readonlyBreadcrumb?.textContent?.trim()).toBe('集团总控台')
    expect(Array.from(host.querySelectorAll('.project-path button')).some(b => b.textContent?.trim() === '集团总控台')).toBe(false)

    // Sidebar marks zero-permission node with lock icon, muted class, and no row-count
    const treeRows = Array.from(host.querySelectorAll('.node'))
    expect(treeRows[0]!.classList.contains('is-name-only')).toBe(true)
    expect(treeRows[0]!.querySelector('.node-lock-icon')).not.toBeNull()
    expect(treeRows[0]!.querySelector('.row-count')).toBeNull()
    expect(treeRows[0]!.querySelector('.node-create-btn')).not.toBeNull()
    expect(treeRows[1]!.querySelector('.row-count')?.textContent?.trim()).toBe('3')

    // 2. Selecting zero-permission directory node shows read-only placeholder + CTA and unmounts TaskPanel
    treeRows[0]!.querySelector<HTMLButtonElement>('.label')!.click()
    await vi.waitFor(() => expect(host.querySelector('.name-only-placeholder')).not.toBeNull())
    expect(host.querySelector('.project-detail-btn')).toBeNull()
    expect(host.querySelector('.task-tabs')).toBeNull()
    expect(host.querySelector('[aria-label="任务筛选"]')).toBeNull()
    expect(host.querySelector('.name-only-placeholder')?.textContent).toContain('在此项目下新建子项目')

    // 3. TaskReleasePicker excludes zero-permission ancestor (myRole=0) from scope dropdown
    const pickerHost = document.createElement('div')
    document.body.append(pickerHost)
    const reader = createProjectTreeReader()
    serveTree(dirTree)
    const pickerApp = createApp(TaskReleasePicker, { projectId: child })
    pickerApp.provide(projectTreeReaderKey, reader)
    pickerApp.mount(pickerHost)
    await vi.waitFor(() => {
      const options = Array.from(pickerHost.querySelectorAll<HTMLOptionElement>('select option'))
      expect(options.some(opt => opt.value === child)).toBe(true)
    })
    const scopeSelect = pickerHost.querySelector('select')!
    const projectOptions = Array.from(scopeSelect.options).map(o => o.value)
    expect(projectOptions).toEqual([child])
    expect(projectOptions).not.toContain(project)
    pickerApp.unmount()
    pickerHost.remove()

    // P2-6: compact mode hides global open count when selected scope is a name-only directory node
    const { layoutState } = await import('../mobile/layout')
    const prevLayout = layoutState.level
    layoutState.level = 'compact'
    try {
      await mount('/tasks/' + project)
      serveTree(dirTree)
      window.dispatchEvent(new Event('focus'))
      await vi.waitFor(() => expect(host.querySelector('h1')?.textContent).toBe('集团总控台'))
      expect(host.querySelector('.compact-head .switcher-count')).toBeNull()

      await router.push('/tasks')
      await vi.waitFor(() => expect(host.querySelector('.compact-head .switcher-name')?.textContent?.trim()).toBe('全部项目'))
      expect(host.querySelector('.compact-head .switcher-count')?.textContent?.trim()).toBe('3')
    } finally {
      layoutState.level = prevLayout
    }
  })
})
