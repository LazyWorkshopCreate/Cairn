import { ApiError, postAnalyticsReadonly, raw } from '../api'

export type DefinitionKind = 'reports' | 'dashboards'
export type GroupKey = Record<string, string>
export interface Group {
  groupKey: GroupKey
  labels: GroupKey
  value: number | null
  numerator?: number
  denominator?: number
}
export interface Dimension {
  field: string
  grain?: string
}
export interface Filter {
  field: string
  op: 'eq' | 'in'
  value?: string
  values?: string[]
}
export interface Spec {
  schemaVersion: number
  source: string
  metric: string
  presentation: string
  groupBy: Dimension[]
  filters: Filter[]
  timeRange?: Record<string, number | string> | null
}
export interface Metric {
  source: string
  metric: string
  groupBy: string[]
  filters: string[]
  dateField: string
  grains: string[]
  presentations: string[]
  timeRanges: string[]
  limitation?: string
}
export interface Catalog {
  metrics: Metric[]
  businessTimeZone: string
}
export interface Summary {
  id: string
  name: string
  version: number
  updatedAt: string
  webUrl: string
}
export interface Page<T> {
  items: T[]
  nextCursor?: string | null
}
export interface Card {
  cardId?: string
  title?: string | null
  reportId?: string
  clientKey?: string
  newReport?: { name: string; spec: Spec }
}
export interface Definition {
  id: string
  name: string
  version: number
  spec?: Spec
  cards?: Card[]
}
export interface OpenDefinition {
  body: Definition
  etag: string
  link: string
}
export interface Run {
  name?: string
  description?: string
  templateKey?: string
  category?: string
  reportId?: string
  definitionVersion?: number
  spec?: Spec
  runContext: string
  asOf: string
  businessDate: string
  resolvedRange?: { from: string; to: string } | null
  metric: string
  source: string
  presentation: string
  groupBy: Dimension[]
  groups: Group[]
  totals: Group
}
export interface DashboardRun {
  templateKey?: string
  category?: string
  name?: string
  description?: string
  asOf: string
  cards: { cardId: string; reportName: string; title?: string; spec?: Spec; reportTemplateKey?: string; result: Run }[]
}
export interface ReportTemplate {
  templateKey: string
  category: string
  name: string
  description: string
  source: string
  metric: string
  presentation: string
  spec: Spec
}
export interface DashboardTemplateCard {
  position: number
  reportTemplateKey: string
  title: string
  reportName: string
  metric: string
  presentation: string
  spec: Spec
}
export interface DashboardTemplate {
  templateKey: string
  category: string
  name: string
  description: string
  cards: DashboardTemplateCard[]
}
export interface TemplatesCatalog {
  reportTemplates: ReportTemplate[]
  dashboardTemplates: DashboardTemplate[]
}
export interface Fact {
  projectId?: string
  projectName?: string
  assigneeDisplayName?: string
  actorDisplayName?: string
  taskId?: string
  eventVersion?: number
  releaseId?: string
  resultId?: string
  webUrl: string
  title?: string
  component?: string
  version?: string
  environment?: string
  action?: string
  outcome?: string
  status?: string
  estimatedPoints?: number | null
  spentPoints?: number | null
  pointsDelta?: number | null
  recordedAt?: string
  noteSummary?: string | null
}
export interface DrillPage extends Page<Fact> {
  asOf: string
}
export type RatioPart = 'numerator' | 'denominator'
export interface DrillTarget {
  run: Run
  group: Group
}
export interface Receipt {
  reportId?: string
  dashboardId?: string
}
export const labels: Record<string, string> = {
  tasksCurrent: '当前任务',
  taskPointLogs: '工作量流水',
  softwareVersions: '软件版本',
  releaseAttempts: '发布结果',
  taskCount: '任务数',
  openTaskCount: '未结任务数',
  overdueTaskCount: '逾期任务数',
  estimatedPoints: '预估点数',
  spentPoints: '已消耗点数',
  remainingPoints: '剩余点数',
  consumedPoints: '净消耗点数',
  versionCount: '版本数',
  attemptCount: '发布次数',
  deploymentSuccessRate: '部署成功率',
  projectId: '项目',
  status: '状态',
  assigneeId: '负责人',
  actorId: '记录人',
  dueDate: '到期日',
  recordedAt: '记录日期',
  component: '组件',
  environment: '环境',
  action: '操作',
  outcome: '结果',
  registeredAt: '登记日期',
  occurredAt: '发生日期',
  version: '版本',
  number: '指标卡',
  line: '折线图',
  bar: '条形图',
  table: '表格',
  todo: '待办',
  in_progress: '进行中',
  blocked: '受阻',
  done: '已完成',
  canceled: '已取消',
  cancelled: '已取消',
  deploy: '部署',
  rollback: '回滚',
  succeeded: '成功',
  success: '成功',
  failed: '失败',
  day: '天',
  week: '周'
}
export const label = (key: string) => labels[key] ?? key
export const formatted = (group: Group, ratio: boolean) =>
  group.value == null
    ? '无部署样本'
    : new Intl.NumberFormat('zh-CN', ratio ? { style: 'percent', maximumFractionDigits: 1 } : {}).format(
        group.value
      )
export const timeText = (timestamp: string) =>
  new Date(timestamp).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false })
export const groupLabel = (run: Run, group: Group) =>
  run.groupBy
    .map((d) =>
      d.field === 'status' || d.field === 'action' || d.field === 'outcome'
        ? label(group.labels[d.field])
        : group.labels[d.field]
    )
    .join(' / ') || '合计'
export const base = (scope: string) => '/v1/projects/' + encodeURIComponent(scope) + '/analytics'
const definitionPath = (scope: string, kind: DefinitionKind, id?: string) =>
  base(scope) + '/' + kind + (id ? '/' + encodeURIComponent(id) : '')

async function checked(response: Response) {
  if (response.ok) return response
  throw await ApiError.from(response)
}
async function read<T>(path: string): Promise<T> {
  return (await checked(await raw(path, { networkOnly: true }))).json()
}
export const getCatalog = (scope: string) => read<Catalog>(base(scope) + '/catalog')
export const getTemplates = (scope: string) => read<TemplatesCatalog>(base(scope) + '/templates')
export const runReportTemplate = (scope: string, templateKey: string) =>
  read<Run>(base(scope) + '/templates/reports/' + encodeURIComponent(templateKey) + '/run')
export const runDashboardTemplate = (scope: string, templateKey: string) =>
  read<DashboardRun>(base(scope) + '/templates/dashboards/' + encodeURIComponent(templateKey) + '/run')
export async function createFromTemplate(
  scope: string,
  kind: DefinitionKind,
  templateKey: string,
  requestId: string,
  name?: string
) {
  const response = await raw(definitionPath(scope, kind) + '/from-template', {
    method: 'POST',
    networkOnly: true,
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      clientRequestId: requestId,
      templateKey,
      ...(name?.trim() ? { name: name.trim() } : {})
    })
  })
  return (await checked(response)).json() as Promise<Receipt>
}
export function listDefinitions(scope: string, kind: DefinitionKind, q = '', cursor = '') {
  const params = new URLSearchParams({ limit: '30' })
  if (q) params.set('q', q)
  if (cursor) params.set('cursor', cursor)
  return read<Page<Summary>>(definitionPath(scope, kind) + '?' + params)
}
export async function getDefinition(
  scope: string,
  kind: DefinitionKind,
  id: string
): Promise<OpenDefinition> {
  const response = await checked(await raw(definitionPath(scope, kind, id), { networkOnly: true }))
  const etag = response.headers.get('ETag')
  const link = /<([^>]+)>\s*;\s*rel="alternate"/i.exec(response.headers.get('Link') ?? '')?.[1]
  if (!etag || !link) throw new Error('服务未返回定义版本或页面链接')
  return { body: await response.json(), etag, link }
}
export const runReport = (scope: string, id: string) =>
  read<Run>(definitionPath(scope, 'reports', id) + '/run')
export const runDashboard = (scope: string, id: string) =>
  read<DashboardRun>(definitionPath(scope, 'dashboards', id) + '/run')
export const preview = (scope: string, spec: Spec) =>
  postAnalyticsReadonly<Run>(base(scope) + '/reports/preview', { spec })
export function drill(scope: string, { run, group }: DrillTarget, ratioPart?: RatioPart, cursor?: string) {
  return postAnalyticsReadonly<DrillPage>(base(scope) + '/reports/drilldown', {
    runContext: run.runContext,
    reportId: run.reportId,
    definitionVersion: run.definitionVersion,
    ...(!run.reportId && run.spec ? { spec: run.spec } : {}),
    groupKey: group.groupKey,
    ratioPart,
    cursor
  })
}
export async function save(
  scope: string,
  kind: DefinitionKind,
  payload: { name: string; spec?: Spec; cards?: Card[] },
  requestId: string,
  original?: OpenDefinition
) {
  const response = await raw(definitionPath(scope, kind, original?.body.id), {
    method: original ? 'PUT' : 'POST',
    networkOnly: true,
    headers: { 'Content-Type': 'application/json', ...(original ? { 'If-Match': original.etag } : {}) },
    body: JSON.stringify({ ...payload, clientRequestId: requestId })
  })
  return (await checked(response)).json() as Promise<Receipt>
}
export async function remove(
  scope: string,
  kind: DefinitionKind,
  original: OpenDefinition,
  requestId: string
) {
  const path =
    definitionPath(scope, kind, original.body.id) + '?clientRequestId=' + encodeURIComponent(requestId)
  await checked(
    await raw(path, { method: 'DELETE', networkOnly: true, headers: { 'If-Match': original.etag } })
  )
}
export const statusOf = (err: unknown) => (err instanceof ApiError ? err.status : undefined)
export function errorText(err: unknown) {
  if (err instanceof ApiError && err.error === 'report_in_use') {
    const boards = err.details?.referencingDashboards
    const names = Array.isArray(boards) ? boards.map((d) => d?.name).filter((n) => typeof n === 'string') : []
    return '请先从引用它的仪表盘移除此报表' + (names.length ? '：' + names.join('、') : '')
  }
  if (err instanceof ApiError && err.error === 'too_many_groups')
    return '结果超过 500 组，请缩短时段或减少分组'
  if (err instanceof ApiError && err.error === 'time_range_required')
    return '日期分组需要统计时段，请选择起止日期或相对时间窗口'
  if (err instanceof ApiError && err.status === 422 && err.field)
    return '请检查字段「' + label(err.field) + '」'
  switch (statusOf(err)) {
    case 401:
      return '登录已失效，请重新登录'
    case 403:
    case 404:
      return '内容不存在或当前账号无权访问'
    case 409:
      return '统计口径或业务日已改变，请重新运行'
    case 412:
      return '报表定义已在其他设备或会话中更新。你的草稿已保留，请核对最新版本。'
    case 429:
      return '统计请求较多，请稍后重试'
    case 503:
      return '统计服务暂时不可用，请重试'
    default:
      return err instanceof ApiError
        ? '请求失败（' + err.status + '）'
        : err instanceof Error
          ? err.message
          : '请求失败，请重试'
  }
}
