import { createApp, h, nextTick, type App } from 'vue'
import { createMemoryHistory, createWebHashHistory, createRouter, type Router } from 'vue-router'
import { router as workbenchRouter } from '../router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '../api'
import AnalyticsPanel from './AnalyticsPanel.vue'
import AnalyticsChart from './AnalyticsChart.vue'
import { remove, type DashboardRun, type Run } from './analyticsApi'
const mocks = vi.hoisted(() => ({ raw: vi.fn(), read: vi.fn() }))
vi.mock('../api', async (original) => ({
  ...(await original<typeof import('../api')>()),
  raw: mocks.raw,
  postAnalyticsReadonly: mocks.read
}))
const scope = 'all',
  root = '/v1/projects/all/analytics'
const reportId = '89b03ab0-fb32-4f47-9dc3-9e0b69a3e6f7',
  boardId = '387e3aab-c354-4f87-a8d1-c540d9432f6f'
const catalog = {
  metrics: [
    {
      source: 'tasksCurrent',
      metric: 'taskCount',
      groupBy: ['projectId', 'status', 'dueDate'],
      filters: ['projectId', 'status', 'dueDate'],
      dateField: 'dueDate',
      grains: ['day', 'week'],
      timeRanges: ['from/to', 'nextNDays'],
      presentations: ['number', 'table', 'bar', 'line']
    }
  ],
  businessTimeZone: 'Asia/Shanghai'
}
const spec = {
  schemaVersion: 1,
  source: 'tasksCurrent',
  metric: 'taskCount',
  presentation: 'number',
  groupBy: [],
  filters: []
}
function run(ratio = false): Run {
  const totals = {
    groupKey: {},
    labels: {},
    value: ratio ? null : 7,
    ...(ratio ? { numerator: 0, denominator: 0 } : {})
  }
  return {
    ...spec,
    metric: ratio ? 'deploymentSuccessRate' : 'taskCount',
    source: ratio ? 'releaseAttempts' : 'tasksCurrent',
    runContext: 'context-1',
    asOf: '2026-11-18T01:00:00Z',
    businessDate: '2026-11-18',
    groups: [totals],
    totals
  }
}
const cardA = '3eb5011f-c407-4ff1-9c26-97e5cd42e42e',
  cardB = 'f0f484d4-b81e-444d-94df-d3394de5ff18'
const cards = [
  { cardId: cardA, reportId, title: '任务' },
  { cardId: cardB, reportId, title: '部署' }
]
const board: DashboardRun = {
  asOf: '2026-11-18T01:00:00Z',
  cards: cards.map((card, i) => ({
    ...card,
    reportName: '团队报表',
    result: { ...run(i === 1), reportId, definitionVersion: 2 }
  }))
}
const json = (data: unknown, status = 200, headers: HeadersInit = { 'Content-Type': 'application/json' }) =>
  new Response(JSON.stringify(data), { status, headers })
const appInstances: App[] = []
let testRouter: Router
function mount(
  props: { kind?: 'reports' | 'dashboards'; definitionId?: string; writable?: boolean; hash?: boolean },
  navigate = vi.fn()
) {
  const element = document.createElement('div')
  document.body.appendChild(element)
  const app = createApp({
    render: () =>
      h(AnalyticsPanel, { scope, writable: props.writable ?? true, ...props, onNavigate: navigate })
  })
  testRouter = createRouter({ history: props.hash ? createWebHashHistory() : createMemoryHistory(), routes: workbenchRouter.options.routes })
  const path = '/tasks/all/analytics'
  app.use(testRouter)
  void testRouter.replace(props.kind && props.definitionId ? path + '/' + props.kind + '/' + props.definitionId : path)
  app.mount(element)
  appInstances.push(app)
  return element
}
function button(host: Element, text: string) {
  const b = Array.from(host.querySelectorAll('button')).find((el) => el.textContent?.trim() === text)
  expect(b, 'button ' + text).toBeDefined()
  return b!
}
async function settle() {
  await new Promise((resolve) => setTimeout(resolve, 0))
  await nextTick()
}
async function click(host: Element, text: string) {
  button(host, text).click()
  await settle()
}
function textInput(input: HTMLInputElement, value: string) {
  input.value = value
  input.dispatchEvent(new Event('input', { bubbles: true }))
}
beforeEach(() => {
  mocks.raw.mockReset()
  mocks.read.mockReset()
})
afterEach(() => {
  for (const a of appInstances.splice(0)) a.unmount()
  document.body.innerHTML = ''
  vi.restoreAllMocks()
})

describe('统计分析面板', () => {
  it('同名项目按各自的 ID 绘制独立趋势线', async () => {
    const result: Run = {
      ...run(),
      presentation: 'line',
      groupBy: [{ field: 'dueDate', grain: 'day' }, { field: 'projectId' }],
      groups: ['p-one', 'p-two'].map((projectId, i) => ({
        groupKey: { dueDate: '2026-11-18', projectId },
        labels: { dueDate: '2026-11-18', projectId: '交付' },
        value: i + 1
      }))
    }
    const element = document.createElement('div')
    const app = createApp({ render: () => h(AnalyticsChart, { run: result }) })
    app.mount(element)
    appInstances.push(app)
    expect(element.querySelectorAll('svg g')).toHaveLength(2)
    expect(element.querySelectorAll('svg circle')).toHaveLength(2)
  })
  it('从目录搜索后按日期分组建报表，保存服务端认可的 spec 并进入回执里的链接目标', async () => {
    const navigate = vi.fn()
    mocks.raw.mockImplementation(async (path: string, init: RequestInit = {}) => {
      if (init.method === 'POST') return json({ reportId }, 201)
      if (path.endsWith('/catalog')) return json(catalog)
      if (path.includes('/templates/dashboards/')) return json({ ...board, name: '研发交付周会总览', category: '交付进度' })
      return json({ items: [] })
    })
    const host = mount({}, navigate)
    await settle()
    await click(host, '报表')
    const searchInput = host.querySelector('[type=search]') as HTMLInputElement
    textInput(searchInput, '本周交付')
    searchInput.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
    await settle()
    expect(new URL(mocks.raw.mock.calls.at(-1)?.[0], 'http://localhost').searchParams.get('q')).toBe(
      '本周交付'
    )
    await click(host, '新建报表')
    textInput(host.querySelector('.name input') as HTMLInputElement, '排期')
    const dimension = host.querySelectorAll('.spec select')[1] as HTMLSelectElement
    dimension.value = 'dueDate'
    dimension.dispatchEvent(new Event('change', { bubbles: true }))
    await settle()
    await click(host, '保存报表')
    const create = mocks.raw.mock.calls.find(([, options]) => options.method === 'POST')
    expect(create?.[0]).toBe(root + '/reports')
    expect(JSON.parse(create?.[1].body)).toMatchObject({
      name: '排期',
      clientRequestId: expect.any(String),
      spec: {
        ...spec,
        presentation: 'table',
        groupBy: [{ field: 'dueDate', grain: 'week' }],
        timeRange: { lastNDays: 30 }
      }
    })
    expect(navigate).toHaveBeenCalledWith('reports', reportId)
  })

  it('在没有 URL.parse 的 WebView 里打开绝对地址的钻取结果并保留原报表', async () => {
    const taskProject = '10000000-0000-4000-8000-000000000001'
    const taskId = '20000000-0000-4000-8000-000000000002'
    mocks.raw.mockImplementation(async (path: string) => path.endsWith('/catalog') ? json(catalog)
      : path.endsWith('/run') ? json(run())
      : json({ id: reportId, name: '会后跟进', version: 1, spec }, 200, {
          ETag: '"r1"', Link: '</tasks/all/analytics/reports/' + reportId + '>; rel="alternate"'
        }))
    mocks.read.mockResolvedValue({
      asOf: board.asOf,
      items: [{ taskId, projectId: taskProject, title: '记录会议行动项', projectName: '发布项目',
        assigneeDisplayName: '已删除用户', webUrl: 'https://work.example.test/tasks/' + taskProject + '/' + taskId },
      { taskId: 'bad-link', title: '无效链接仍能显示', webUrl: 'https://[invalid' }]
    })
    const host = mount({ kind: 'reports', definitionId: reportId, hash: true })
    await settle()
    const path = '/tasks/all/analytics/reports/' + reportId
    await testRouter.replace({ path, query: { period: 'week' } })
    const parse = vi.spyOn(URL, 'parse').mockImplementation(() => { throw new TypeError('URL.parse is unavailable') })
    try {
      await click(host, '7')
    } finally {
      parse.mockRestore()
    }
    const link = host.querySelector<HTMLAnchorElement>('aside a')!
    expect(link.textContent).toBe('记录会议行动项')
    expect(link.getAttribute('href')).toContain('#/tasks/all/analytics/reports/')
    expect(host.textContent).toContain('发布项目 · 已删除用户')
    expect(host.querySelector('aside')?.textContent).toContain('无效链接仍能显示')
    expect(host.querySelectorAll('aside a')).toHaveLength(1)
    const navigation = new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 })
    link.dispatchEvent(navigation)
    expect(navigation.defaultPrevented).toBe(true)
    await vi.waitFor(() => expect(testRouter.currentRoute.value.query).toEqual({ period: 'week', task: taskId, taskProject }))
    expect(testRouter.currentRoute.value.path).toBe(path)
    expect(host.textContent).toContain('会后跟进')
  })

  it('钻取被拒后清空上次可见的报表、分组和明细', async () => {
    mocks.raw.mockImplementation(async (path: string) =>
      path.endsWith('/catalog')
        ? json(catalog)
        : path.endsWith('/run')
          ? json(run())
          : json({ id: reportId, name: '可见的敏感标题', version: 1, spec }, 200, {
              ETag: '"r1"',
              Link: '</tasks/all/analytics/reports/' + reportId + '>; rel="alternate"'
            })
    )
    mocks.read
      .mockResolvedValueOnce({
        asOf: board.asOf,
        items: [{ taskId: 'x', title: '敏感任务标题', webUrl: '/tasks/10000000-0000-4000-8000-000000000001/20000000-0000-4000-8000-000000000002' }]
      })
      .mockRejectedValueOnce(new ApiError(403, '无权访问'))
    const host = mount({ kind: 'reports', definitionId: reportId, writable: false })
    await settle()
    await click(host, '7')
    expect(host.textContent).toContain('敏感任务标题')
    await click(host, '刷新明细')
    expect(host.textContent).not.toContain('敏感标题')
    expect(host.textContent).not.toContain('敏感任务标题')
    expect(host.querySelector('.chart')).toBeNull()
    expect(host.querySelector('aside')).toBeNull()
    expect(host.textContent).toContain('无权访问')
  })

  it('只读成员预览与零维钻取使用只读 POST，409 后重运行并以新的上下文打开明细', async () => {
    mocks.raw.mockImplementation(async (path: string) =>
      path.includes('/templates/dashboards/')
        ? json({ ...board, name: '研发交付周会总览', category: '交付进度' })
        : json(path.endsWith('/catalog') ? catalog : { items: [] })
    )
    let previews = 0,
      drills = 0
    mocks.read.mockImplementation(async (path: string) => {
      if (path.endsWith('/preview')) return { ...run(), runContext: 'preview-' + ++previews }
      if (++drills === 2) throw new ApiError(409, 'rerun_required')
      return {
        asOf: '2026-11-18T02:00:00Z',
        items: [{ taskId: 'x', title: '发布后回访', webUrl: '/tasks/10000000-0000-4000-8000-000000000001/20000000-0000-4000-8000-000000000002' }]
      }
    })
    const host = mount({ writable: false })
    await settle()
    await click(host, '报表')
    await click(host, '临时报表预览')
    await click(host, '预览数据')
    expect(host.textContent).not.toContain('保存报表')
    await click(host, '7')
    expect(mocks.read.mock.calls[1]).toEqual([
      root + '/reports/drilldown',
      expect.objectContaining({ groupKey: {}, runContext: 'preview-1', ratioPart: undefined })
    ])
    expect(host.textContent).toContain('发布后回访')
    await click(host, '刷新明细')
    expect(host.textContent).not.toContain('发布后回访')
    await click(host, '重新运行报表')
    expect(mocks.read.mock.calls.at(-1)?.[1].runContext).toBe('preview-2')
    expect(host.querySelector('aside a')?.getAttribute('href')).toBe('/tasks/10000000-0000-4000-8000-000000000001/20000000-0000-4000-8000-000000000002')
  })
  it('多卡报表识别空分母，分子和分母切换从第一页开始，失败不显示虚假的数值', async () => {
    let fail = false
    mocks.raw.mockImplementation(async (path: string) =>
      path.endsWith('/run')
        ? fail
          ? json({ error: 'analytics_busy' }, 503)
          : json(board)
        : json({ id: boardId, name: '交付周会', version: 1, cards }, 200, {
            ETag: '"board-1"',
            Link: '</tasks/all/analytics/dashboards/' + boardId + '>; rel="alternate"'
          })
    )
    mocks.read.mockResolvedValue({
      asOf: board.asOf,
      items: [{ resultId: 'x', version: '1.0', component: 'api', webUrl: '/tasks/p/releases/r?result=x' }],
      nextCursor: 'page2'
    })
    const host = mount({ kind: 'dashboards', definitionId: boardId, writable: false })
    await settle()
    expect(host.querySelectorAll('article')).toHaveLength(2)
    await click(host, '无部署样本')
    await click(host, '更多明细')
    await click(host, '成功部署（分子）')
    expect(mocks.read.mock.calls[1][1]).toMatchObject({ ratioPart: 'denominator', cursor: 'page2' })
    expect(mocks.read.mock.calls[2][1]).toMatchObject({
      groupKey: {},
      ratioPart: 'numerator',
      cursor: undefined,
      definitionVersion: 2
    })
    await click(host, '关闭')
    fail = true
    await click(host, '刷新')
    expect(host.querySelector('article')).toBeNull()
    expect(host.textContent).toContain('暂时不可用')
  })
  it('新增仪表盘一次提交复用卡片与内联报表，两者保留各自身份', async () => {
    const navigate = vi.fn()
    mocks.raw.mockImplementation(async (path: string, init: RequestInit = {}) => {
      if (init.method === 'POST') return json({ dashboardId: boardId }, 201)
      if (path.endsWith('/catalog')) return json(catalog)
      return json({ items: path.includes('/reports?') ? [{ id: reportId, name: '任务进度' }] : [] })
    })
    const host = mount({ kind: 'dashboards' }, navigate)
    await settle()
    await click(host, '新建仪表盘')
    textInput(host.querySelector('.name input') as HTMLInputElement, '交付周会')
    await click(host, '添加 · 任务进度')
    await click(host, '添加新报表')
    const input = Array.from(host.querySelectorAll('label'))
      .find((el) => el.textContent?.trim() === '新报表名称')
      ?.querySelector('input')
    expect(input).toBeDefined()
    textInput(input!, '本周任务')
    await click(host, '保存仪表盘')
    const call = mocks.raw.mock.calls.find(([, opts]) => opts.method === 'POST')
    expect(call?.[0]).toBe(root + '/dashboards')
    const write = JSON.parse(call?.[1].body)
    expect(write.cards).toEqual([
      { reportId, title: null },
      { clientKey: expect.any(String), newReport: { name: '本周任务', spec }, title: null }
    ])
    expect(navigate).toHaveBeenCalledWith('dashboards', boardId)
  })
  it('412 保留卡片顺序与新名称，核对后使用新 ETag 和同一请求键重试', async () => {
    let version = 1
    const puts: {
      tag: string | null
      body: { cards: { cardId: string }[]; name: string; clientRequestId: string }
    }[] = []
    mocks.raw.mockImplementation(async (path: string, init: RequestInit = {}) => {
      if (init.method === 'PUT') {
        puts.push({ tag: new Headers(init.headers).get('If-Match'), body: JSON.parse(String(init.body)) })
        if (puts.length === 1) {
          version = 2
          return json({ error: 'version_conflict' }, 412)
        }
        version = 3
        return json({ dashboardId: boardId })
      }
      if (path.includes('/reports?')) return json({ items: [{ id: reportId, name: '团队报表' }] })
      if (path.endsWith('/run')) return json(board)
      return json(
        { id: boardId, name: version === 1 ? '交付周会' : '其他人保存的定义', version, cards },
        200,
        {
          ETag: '"board-' + version + '"',
          Link: '</tasks/all/analytics/dashboards/' + boardId + '>; rel="alternate"'
        }
      )
    })
    const host = mount({ kind: 'dashboards', definitionId: boardId })
    await settle()
    await click(host, '编辑')
    await click(host, '下移')
    const input = host.querySelector('.name input') as HTMLInputElement
    textInput(input, '修订草稿')
    await settle()
    await click(host, '保存仪表盘')
    expect(puts[0].body.cards.map((c: { cardId: string }) => c.cardId)).toEqual([cardB, cardA])
    expect(host.textContent).toContain('草稿已保留')
    expect(input.value).toBe('修订草稿')
    await click(host, '读取最新定义')
    expect(host.textContent).toContain('其他人保存的定义')
    await click(host, '我已核对，采用此版本')
    await click(host, '保存仪表盘')
    expect(puts.map((p) => p.tag)).toEqual(['"board-1"', '"board-2"'])
    expect(puts[1].body).toEqual(puts[0].body)
  })
  it('删除通过当前定义的强 ETag 与查询参数发送无正文请求', async () => {
    mocks.raw.mockResolvedValue(json({ deleted: true }))
    await remove(
      scope,
      'reports',
      { body: { id: reportId, name: '任务', version: 2 }, etag: '"report-v2"', link: '/tasks/all/report' },
      'request-key'
    )
    expect(mocks.raw).toHaveBeenCalledExactlyOnceWith(
      root + '/reports/' + reportId + '?clientRequestId=request-key',
      { method: 'DELETE', networkOnly: true, headers: { 'If-Match': '"report-v2"' } }
    )
  })

  it('支持浏览内置模板、免保存实时运行与下钻，并一键从模板新建报表', async () => {
    const navigate = vi.fn()
    const tplSpec = {
      schemaVersion: 1,
      source: 'taskPointLogs',
      metric: 'consumedPoints',
      presentation: 'bar',
      groupBy: [{ field: 'actorId' }],
      filters: []
    }
    mocks.raw.mockImplementation(async (path: string, init: RequestInit = {}) => {
      if (path.includes('/templates/dashboards/')) {
        return json({ ...board, name: '研发交付周会总览', category: '交付进度' })
      }
      if (path.endsWith('/templates')) {
        return json({
          dashboardTemplates: [
            {
              templateKey: 'workload-and-burn-tracker',
              category: '工作量追踪',
              name: '工作量与消耗追踪看板',
              description: '聚焦 Story Points 负荷与燃尽节奏',
              cards: [
                {
                  position: 0,
                  reportTemplateKey: 'workload-consumed-daily-14d',
                  title: '成员净消耗',
                  reportName: '成员净消耗',
                  metric: 'consumedPoints',
                  presentation: 'bar',
                  spec: tplSpec
                }
              ]
            }
          ],
          reportTemplates: [
            {
              templateKey: 'workload-consumed-daily-14d',
              category: '工作量追踪',
              name: '近 14 天工作量消耗趋势',
              description: '按天追踪净消耗点数',
              source: 'taskPointLogs',
              metric: 'consumedPoints',
              presentation: 'bar',
              spec: tplSpec
            }
          ]
        })
      }
      if (path.endsWith('/templates/reports/workload-consumed-daily-14d/run')) {
        return json({
          templateKey: 'workload-consumed-daily-14d',
          category: '工作量追踪',
          name: '近 14 天工作量消耗趋势',
          description: '按天追踪净消耗点数',
          spec: tplSpec,
          runContext: 'tpl-ctx-1',
          asOf: '2026-11-19T08:00:00Z',
          businessDate: '2026-11-19',
          source: 'taskPointLogs',
          metric: 'consumedPoints',
          presentation: 'bar',
          groupBy: [{ field: 'actorId' }],
          groups: [{ groupKey: { actorId: 'u1' }, labels: { actorId: 'Alice' }, value: 3.5 }],
          totals: { groupKey: {}, labels: {}, value: 3.5 }
        })
      }
      if (path.endsWith('/reports/from-template') && init.method === 'POST') {
        const body = JSON.parse(String(init.body))
        expect(body.templateKey).toBe('workload-consumed-daily-14d')
        expect(body.clientRequestId).toBeTruthy()
        return json({ reportId }, 201)
      }
      return json({ items: [] })
    })
    mocks.read.mockResolvedValue({
      asOf: '2026-11-19T08:00:00Z',
      items: [
        {
          taskId: '11111111-1111-4111-8111-111111111111',
          eventVersion: 3,
          projectId: '22222222-2222-4222-8222-222222222222',
          projectName: '核心平台',
          title: '工作量冲正核验',
          actorDisplayName: 'Alice',
          pointsDelta: -1.5,
          recordedAt: '2026-11-19T07:30:00Z',
          webUrl: '/tasks/22222222-2222-4222-8222-222222222222/11111111-1111-4111-8111-111111111111'
        }
      ],
      nextCursor: null
    })

    const host = mount({}, navigate)
    await settle()
    await click(host, '内置模板')
    expect(host.textContent).toContain('工作量与消耗追踪看板')
    expect(host.textContent).toContain('近 14 天工作量消耗趋势')

    // Open built-in report template directly
    const viewButtons = Array.from(host.querySelectorAll('button')).filter(b => b.textContent?.trim() === '查看')
    expect(viewButtons.length).toBe(2)
    viewButtons[1]!.click()
    await settle()
    expect(host.textContent).toContain('内置报表')
    expect(host.textContent).toContain('Alice')

    // Drill into built-in template run -> passes spec & renders pointsDelta reversal badge
    host.querySelector<HTMLButtonElement>('.bar-row')!.click()
    await settle()
    expect(mocks.read).toHaveBeenCalledWith(
      root + '/reports/drilldown',
      expect.objectContaining({ runContext: 'tpl-ctx-1', spec: tplSpec, groupKey: { actorId: 'u1' } })
    )
    expect(host.textContent).toContain('-1.5 点（冲正）')

    // One-click create saved report from template
    await click(host, '从模板新建报表')
    expect(navigate).toHaveBeenCalledWith('reports', reportId)
  })

  it('折线图与条形图在含负数冲正净值时正确绘制零基线与合法坐标', async () => {
    const negLine: Run = {
      ...run(),
      source: 'taskPointLogs',
      metric: 'consumedPoints',
      presentation: 'line',
      groupBy: [{ field: 'recordedAt', grain: 'day' }],
      groups: [
        { groupKey: { recordedAt: '2026-11-18' }, labels: { recordedAt: '2026-11-18' }, value: 4 },
        { groupKey: { recordedAt: '2026-11-19' }, labels: { recordedAt: '2026-11-19' }, value: -2 }
      ],
      totals: { groupKey: {}, labels: {}, value: 2 }
    }
    const element = document.createElement('div')
    const app = createApp({ render: () => h(AnalyticsChart, { run: negLine }) })
    app.mount(element)
    appInstances.push(app)
    expect(element.querySelector('line[stroke-dasharray="4 3"]')).not.toBeNull()
    const circles = Array.from(element.querySelectorAll('svg circle'))
    expect(circles).toHaveLength(2)
    for (const c of circles) {
      const cy = Number(c.getAttribute('cy'))
      expect(cy).toBeGreaterThanOrEqual(14)
      expect(cy).toBeLessThanOrEqual(146)
    }
  })

  it('默认进入实时默认仪表盘，支持 KPI 摘要下钻、切换内置看板与一键另存为仪表盘', async () => {
    const navigate = vi.fn()
    const weeklyBoard: DashboardRun = {
      templateKey: 'weekly-delivery-overview',
      category: '交付进度',
      name: '研发交付周会总览',
      asOf: '2026-11-20T00:00:00Z',
      cards: [
        {
          cardId: 'tpl-c1',
          reportTemplateKey: 'tasks-by-status',
          title: '任务状态分布',
          reportName: '任务状态分布',
          spec,
          result: { ...run(), templateKey: 'tasks-by-status', spec },
        },
        {
          cardId: 'tpl-c2',
          reportTemplateKey: 'release-success-rate-4w',
          title: '近 4 周生产部署成功率',
          reportName: '近 4 周生产部署成功率',
          spec,
          result: { ...run(true), templateKey: 'release-success-rate-4w', spec },
        },
      ],
    }
    const workloadBoard: DashboardRun = {
      templateKey: 'workload-and-burn-tracker',
      category: '工作量追踪',
      name: '工作量与消耗追踪看板',
      asOf: '2026-11-20T00:00:00Z',
      cards: [
        {
          cardId: 'tpl-w1',
          reportTemplateKey: 'workload-estimated-by-assignee',
          title: '成员预估负荷（点数）',
          reportName: '成员预估负荷（点数）',
          spec,
          result: { ...run(), templateKey: 'workload-estimated-by-assignee', metric: 'estimatedPoints', spec },
        },
      ],
    }
    mocks.raw.mockImplementation(async (path: string, init: RequestInit = {}) => {
      if (path.endsWith('/templates/dashboards/weekly-delivery-overview/run')) return json(weeklyBoard)
      if (path.endsWith('/templates/dashboards/workload-and-burn-tracker/run')) return json(workloadBoard)
      if (path.endsWith('/dashboards/from-template') && init.method === 'POST') {
        const body = JSON.parse(String(init.body))
        expect(body.templateKey).toBe('workload-and-burn-tracker')
        return json({ dashboardId: boardId }, 201)
      }
      if (path.includes('/dashboards?')) {
        return json({
          items: [{ id: boardId, name: '团队周会看板', version: 2, updatedAt: '2026-11-20T00:00:00Z', webUrl: '/tasks/all/analytics/dashboards/' + boardId }],
        })
      }
      return json({ items: [] })
    })
    mocks.read.mockResolvedValue({
      asOf: '2026-11-20T00:00:00Z',
      items: [{ taskId: '11111111-1111-4111-8111-111111111111', projectId: '22222222-2222-4222-8222-222222222222', title: '默认看板下钻任务', webUrl: '/tasks/22222222-2222-4222-8222-222222222222/11111111-1111-4111-8111-111111111111' }],
      nextCursor: null,
    })

    const host = mount({}, navigate)
    await settle()

    // Lands directly on 默认仪表盘 with KPI tiles and cards
    expect(button(host, '默认仪表盘').getAttribute('aria-pressed')).toBe('true')
    expect(host.textContent).toContain('研发交付周会总览')
    expect(host.querySelectorAll('.kpi-tile')).toHaveLength(2)
    expect(host.querySelectorAll('.dash-card')).toHaveLength(2)

    // Clicking KPI tile drills down directly
    host.querySelector<HTMLButtonElement>('.kpi-tile')!.click()
    await settle()
    expect(host.textContent).toContain('默认看板下钻任务')
    await click(host, '关闭')

    // Switch preset to workload-and-burn-tracker
    const presetSelect = host.querySelector<HTMLSelectElement>('select[aria-label="默认看板预设"]')!
    presetSelect.value = 'workload-and-burn-tracker'
    presetSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await settle()
    expect(host.textContent).toContain('工作量与消耗追踪看板')
    expect(host.querySelectorAll('.kpi-tile')).toHaveLength(1)

    // Save default dashboard preset as a saved editable dashboard
    await click(host, '另存为仪表盘')
    expect(navigate).toHaveBeenCalledWith('dashboards', boardId)

    // Saved dashboards list renders TaskList-aligned table
    await click(host, '仪表盘')
    expect(host.querySelector('table.analytics-table')).not.toBeNull()
    expect(host.textContent).toContain('团队周会看板')
  })
})
