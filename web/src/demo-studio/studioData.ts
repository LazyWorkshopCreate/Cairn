/**
 * 交互式示例工作台的离线演示数据。
 *
 * 全部内容均为虚构示例（溪谷环线、路标石研发、山脊档案），不请求任何服务端接口，
 * 也不包含真实凭据、令牌或外部域名。单所有者语义与 Cairn 安全边界保持一致。
 */

export type StudioModule = 'document' | 'task' | 'site' | 'share'
export type StudioModuleTab = 'all' | StudioModule
export type StudioDemoState = 'normal' | 'empty' | 'offline'
export type StudioRisk = 'normal' | 'attention' | 'high'
export type TrendRange = '7d' | '30d' | '90d'
export type TrendMetric = 'revisions' | 'settled' | 'releases'
export type StudioSortKey = 'updated' | 'title' | 'status' | 'metric'

export interface StudioWorkspace {
  id: string
  name: string
  description: string
  code: string
}

export interface StudioTimelineItem {
  at: string
  text: string
}

export interface StudioMetaItem {
  label: string
  value: string
}

export interface StudioEntry {
  id: string
  workspaceId: string
  module: StudioModule
  title: string
  path: string
  summary: string
  status: string
  risk: StudioRisk
  updatedAt: string
  sortStamp: number
  metricLabel: string
  metricValue: number
  revisions: number
  points?: number
  rollbackReady?: boolean
  protected?: boolean
  pendingSync?: boolean
  synced?: boolean
  reviewed?: boolean
  isPlan?: boolean
  badges: string[]
  meta: StudioMetaItem[]
  timeline: StudioTimelineItem[]
}

export interface StudioKpis {
  health: number
  totalDocs: number
  reviewedDocs: number
  revisionsThisWeek: number
  settledPoints: number
  reversedPoints: number
  plannedPoints: number
  planCount: number
  publishedSites: number
  rollbackReady: number
  activeShares: number
  protectedShares: number
  totalCount: number
}

export interface TrendPoint {
  key: string
  date: string
  value: number
  reversal: number
  note: string
}

export const STUDIO_WORKSPACES: StudioWorkspace[] = [
  { id: 'ridge', name: '溪谷环线', description: '户外路线与实地踏勘笔记', code: 'XV' },
  { id: 'marker', name: '路标石研发', description: '自研工具与发布检视', code: 'LB' },
  { id: 'archive', name: '山脊档案', description: '长期归档与站点快照', code: 'SJ' },
]

export const MODULE_LABELS: Record<StudioModule, string> = {
  document: '知识文档',
  task: '任务与需求',
  site: '静态站点',
  share: '外部分享',
}

export const MODULE_TABS: { key: StudioModuleTab; label: string }[] = [
  { key: 'all', label: '全部' },
  { key: 'document', label: '知识文档' },
  { key: 'task', label: '任务与需求' },
  { key: 'site', label: '静态站点' },
  { key: 'share', label: '外部分享' },
]

export const TREND_RANGES: { key: TrendRange; label: string }[] = [
  { key: '7d', label: '7 天' },
  { key: '30d', label: '30 天' },
  { key: '90d', label: '90 天' },
]

export const TREND_METRICS: { key: TrendMetric; label: string; unit: string }[] = [
  { key: 'revisions', label: '修订活动', unit: '次' },
  { key: 'settled', label: 'SP 结算', unit: 'SP' },
  { key: 'releases', label: '发布与分享', unit: '项' },
]

export const STATUS_ICONS: Record<string, 'check' | 'edit' | 'history' | 'eye' | 'lock' | 'cloud' | 'calendar' | 'info'> = {
  已复核: 'check',
  待复核: 'eye',
  修订中: 'edit',
  已结清: 'check',
  进行中: 'edit',
  已冲正: 'history',
  已发布: 'check',
  待回滚: 'history',
  草稿: 'edit',
  生效中: 'lock',
  已暂停: 'info',
  已到期: 'calendar',
  待同步: 'cloud',
}

const SHARED_BOUNDARIES = ['单所有者', '默认拒绝', '本机优先']

function entry(data: Omit<StudioEntry, 'badges' | 'revisions'> & { badges?: string[]; revisions?: number }): StudioEntry {
  return {
    revisions: 0,
    ...data,
    badges: [...SHARED_BOUNDARIES, ...(data.badges ?? [])],
  }
}

const BASE_ENTRIES: StudioEntry[] = [
  // ── 溪谷环线 ────────────────────────────────────────────────────────────
  entry({
    id: 'rd-doc-1', workspaceId: 'ridge', module: 'document',
    title: '溪谷环线 · 补水点踏勘', path: '溪谷环线 / 实地踏勘 / 补水点.md',
    summary: '记录 4 处山泉与 2 处营地水源的流量、季节性与绕行距离。',
    status: '已复核', risk: 'normal', updatedAt: '06-18 14:20', sortStamp: 202606181420,
    metricLabel: '3 次修订', metricValue: 3, revisions: 3, reviewed: true,
    meta: [
      { label: '所在空间', value: '溪谷环线' },
      { label: '修订版本', value: 'v7 · 3 次本周修订' },
      { label: '预览边界', value: 'text/plain + nosniff' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [
      { at: '06-18 14:20', text: '复核第 7 版补水点坐标，标记旱季备选路线' },
      { at: '06-16 09:05', text: '补充北坡溪流枯水期实测记录' },
      { at: '06-12 17:40', text: '由踏勘草稿转为正式页面' },
    ],
    badges: ['预览沙箱隔离', '附件强制下载'],
  }),
  entry({
    id: 'rd-doc-2', workspaceId: 'ridge', module: 'document',
    title: '北坡岔口路标校准', path: '溪谷环线 / 路标 / 北坡岔口.md',
    summary: '三处木制路标的方位角与夜间反光贴复核清单。',
    status: '待复核', risk: 'attention', updatedAt: '06-18 11:08', sortStamp: 202606181108,
    metricLabel: '2 次修订', metricValue: 2, revisions: 2,
    badges: ['预览沙箱隔离'],
    meta: [
      { label: '所在空间', value: '溪谷环线' },
      { label: '修订版本', value: 'v4 · 2 次本周修订' },
      { label: '关联任务', value: '路标石研发 · 离线缓存校验' },
      { label: '最近校核', value: '待 LocalOwner 复核' },
    ],
    timeline: [
      { at: '06-18 11:08', text: '更新岔口木牌方位角，待复核后发布' },
      { at: '06-15 16:22', text: '加入夜间反光贴间距示意' },
    ],
  }),
  entry({
    id: 'rd-doc-3', workspaceId: 'ridge', module: 'document',
    title: '雨雾天导航备忘', path: '溪谷环线 / 安全 / 雨雾天导航.md',
    summary: '低能见度段的地标、撤退点与无线电联络节奏。',
    status: '已复核', risk: 'normal', updatedAt: '06-14 08:52', sortStamp: 202606140852,
    metricLabel: '1 次修订', metricValue: 1, revisions: 1, reviewed: true,
    badges: ['预览沙箱隔离'],
    meta: [
      { label: '所在空间', value: '溪谷环线' },
      { label: '修订版本', value: 'v3 · 1 次本周修订' },
      { label: '访问范围', value: '仅本机工作区' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [
      { at: '06-14 08:52', text: '复核撤退点编号与等高线对齐' },
      { at: '06-10 20:15', text: '建立备忘页' },
    ],
  }),
  entry({
    id: 'rd-doc-4', workspaceId: 'ridge', module: 'document',
    title: '营地垃圾带离清单', path: '溪谷环线 / 安全 / 无痕营地.md',
    summary: '按营地分组的可带离物与可回收分类提示。',
    status: '已复核', risk: 'normal', updatedAt: '06-11 19:30', sortStamp: 202606111930,
    metricLabel: '1 次修订', metricValue: 1, revisions: 1, reviewed: true,
    badges: ['预览沙箱隔离'],
    meta: [
      { label: '所在空间', value: '溪谷环线' },
      { label: '修订版本', value: 'v2 · 1 次本周修订' },
      { label: '访问范围', value: '仅本机工作区' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [{ at: '06-11 19:30', text: '核对三类营地清点表' }],
  }),
  entry({
    id: 'rd-task-1', workspaceId: 'ridge', module: 'task',
    title: '发布检视 · 路线手册静态包 CSP', path: '任务 / 发布检视 / CSP 复核',
    summary: '核对发布包脚本源白名单与沙箱属性，禁止同源放宽。',
    status: '已结清', risk: 'normal', updatedAt: '06-18 13:10', sortStamp: 202606181310,
    metricLabel: '+5 SP', metricValue: 5, points: 5,
    badges: ['CSP 沙箱隔离'],
    meta: [
      { label: '所属项目', value: '溪谷发布检视' },
      { label: 'Story Points', value: '+5 SP（已结清）' },
      { label: '工作流', value: '待复核 → 已结清' },
      { label: '关联站点', value: '溪谷路线手册' },
    ],
    timeline: [
      { at: '06-18 13:10', text: '结算 +5 SP，确认无 allow-same-origin 放宽' },
      { at: '06-17 10:40', text: '完成脚本源清单核对' },
    ],
  }),
  entry({
    id: 'rd-task-2', workspaceId: 'ridge', module: 'task',
    title: '路标石研发 · 离线缓存校验', path: '任务 / 路标石研发 / 离线缓存',
    summary: '验证 SQLCipher 本地缓存与待同步队列在断网恢复后的幂等性。',
    status: '进行中', risk: 'attention', updatedAt: '06-17 16:45', sortStamp: 202606171645,
    metricLabel: '+8 SP', metricValue: 8, points: 8,
    badges: ['SQLCipher 本机缓存', '同步队列'],
    meta: [
      { label: '所属项目', value: '路标石研发' },
      { label: 'Story Points', value: '+8 SP（计划）' },
      { label: '工作流', value: '进行中' },
      { label: '设备范围', value: '本机单设备' },
    ],
    timeline: [
      { at: '06-17 16:45', text: '补充断网重启后的待同步计数断言' },
      { at: '06-15 11:20', text: '拆分为缓存写入与出站同步两项' },
    ],
  }),
  entry({
    id: 'rd-task-3', workspaceId: 'ridge', module: 'task',
    title: '冲正 · 重复计入的 2 SP', path: '任务 / 结算冲正 / 第 14 轮',
    summary: '同一检视任务在周结算与发布结算中重复计入，执行负向冲正。',
    status: '已冲正', risk: 'high', updatedAt: '06-16 10:12', sortStamp: 202606161012,
    metricLabel: '-2 SP', metricValue: -2, points: -2,
    badges: ['结算冲正留痕'],
    meta: [
      { label: '所属项目', value: '结算校准' },
      { label: 'Story Points', value: '-2 SP（冲正）' },
      { label: '冲正原因', value: '重复计入第 14 轮结算' },
      { label: '处理人', value: 'LocalOwner' },
    ],
    timeline: [
      { at: '06-16 10:12', text: '执行 -2 SP 负向冲正并保留原始结算记录' },
      { at: '06-15 18:03', text: '发现重复的 Story Points 归集' },
    ],
  }),
  entry({
    id: 'rd-site-1', workspaceId: 'ridge', module: 'site',
    title: '溪谷路线手册', path: 'sites / xigu-guide / r14',
    summary: '按路线分段的只读静态手册，附带离线索引与回滚包。',
    status: '已发布', risk: 'normal', updatedAt: '06-18 09:30', sortStamp: 202606180930,
    metricLabel: 'r14 · 可回滚', metricValue: 14, rollbackReady: true,
    badges: ['CSP 沙箱隔离', '版本化发布包', '独立站点边界'],
    meta: [
      { label: '当前版本', value: 'r14（可回滚至 r13）' },
      { label: '可见性', value: 'Private + 短链' },
      { label: '隔离策略', value: 'sandbox allow-scripts，无同源许可' },
      { label: '回滚准备', value: '就绪 · 保留前 3 个版本' },
    ],
    timeline: [
      { at: '06-18 09:30', text: '发布 r14，回滚包校验通过' },
      { at: '06-11 09:10', text: '发布 r13，新增补水点附注' },
    ],
  }),
  entry({
    id: 'rd-site-2', workspaceId: 'ridge', module: 'site',
    title: '山脊观测日志', path: 'sites / ridge-log / r6',
    summary: '按日期聚合的天气与能见度观测快照。',
    status: '已发布', risk: 'normal', updatedAt: '06-13 15:40', sortStamp: 202606131540,
    metricLabel: 'r6 · 可回滚', metricValue: 6, rollbackReady: true,
    badges: ['CSP 沙箱隔离', '版本化发布包'],
    meta: [
      { label: '当前版本', value: 'r6（可回滚至 r5）' },
      { label: '可见性', value: '仅本机预览' },
      { label: '隔离策略', value: 'sandbox allow-scripts，无同源许可' },
      { label: '回滚准备', value: '就绪' },
    ],
    timeline: [{ at: '06-13 15:40', text: '发布 r6 并保留 r5 回滚包' }],
  }),
  entry({
    id: 'rd-site-3', workspaceId: 'ridge', module: 'site',
    title: '离线地图索引', path: 'sites / offline-map / r3',
    summary: '离线瓦片索引页，当前等待下一轮发布窗口。',
    status: '草稿', risk: 'attention', updatedAt: '06-12 12:05', sortStamp: 202606121205,
    metricLabel: 'r3 · 未发布', metricValue: 3,
    badges: ['CSP 沙箱隔离'],
    meta: [
      { label: '当前版本', value: 'r3 草稿' },
      { label: '可见性', value: '仅本机预览' },
      { label: '待办', value: '瓦片许可清单复核' },
      { label: '回滚准备', value: '未发布，无需回滚' },
    ],
    timeline: [{ at: '06-12 12:05', text: '生成 r3 草稿，等待许可清单确认' }],
  }),
  entry({
    id: 'rd-share-1', workspaceId: 'ridge', module: 'share',
    title: '补水点清单（只读）', path: '/share/rd-water-v3',
    summary: '单页只读分享，无口令，7 天后到期。',
    status: '生效中', risk: 'normal', updatedAt: '06-17 18:00', sortStamp: 202606171800,
    metricLabel: 'TTL 7 天', metricValue: 7, protected: false,
    badges: ['scriptless iframe', '路径作用域', 'TTL 保护'],
    meta: [
      { label: '分享层级', value: '单页' },
      { label: '访问保护', value: 'TTL 7 天' },
      { label: '渲染边界', value: '无脚本 iframe srcdoc' },
      { label: '管理凭据', value: '访客请求剥离管理 Cookie' },
    ],
    timeline: [{ at: '06-17 18:00', text: '启用单页只读分享，设置 7 天有效期' }],
  }),
  entry({
    id: 'rd-share-2', workspaceId: 'ridge', module: 'share',
    title: '北坡岔口路线图（口令）', path: '/share/rd-north-v2',
    summary: '子树与子页分享，启用 PBKDF2 口令与 TTL 24 小时。',
    status: '生效中', risk: 'normal', updatedAt: '06-18 08:15', sortStamp: 202606180815,
    metricLabel: '口令 + 24h', metricValue: 24, protected: true,
    badges: ['PBKDF2 口令', 'TTL 保护', 'scriptless iframe'],
    meta: [
      { label: '分享层级', value: '子树与子页' },
      { label: '访问保护', value: '口令 + TTL 24 小时' },
      { label: '渲染边界', value: '无脚本 iframe srcdoc' },
      { label: '管理凭据', value: '访客请求剥离管理 Cookie' },
    ],
    timeline: [
      { at: '06-18 08:15', text: '续期 24 小时并保留口令保护' },
      { at: '06-14 08:15', text: '创建子树只读分享' },
    ],
  }),
  entry({
    id: 'rd-share-3', workspaceId: 'ridge', module: 'share',
    title: '踏勘照片集（TTL 24h）', path: '/share/rd-photo-v1',
    summary: '临时外部分享，附件强制下载并禁止脚本。',
    status: '已暂停', risk: 'attention', updatedAt: '06-15 13:55', sortStamp: 202606151355,
    metricLabel: '已暂停', metricValue: 0, protected: true,
    badges: ['PBKDF2 口令', '附件强制下载'],
    meta: [
      { label: '分享层级', value: '单页' },
      { label: '访问保护', value: '口令 + 暂停中' },
      { label: '资源边界', value: 'Content-Disposition: attachment' },
      { label: '状态', value: '已暂停，可恢复' },
    ],
    timeline: [{ at: '06-15 13:55', text: '踏勘结束后暂停外部分享' }],
  }),

  // ── 路标石研发 ──────────────────────────────────────────────────────────
  entry({
    id: 'mk-doc-1', workspaceId: 'marker', module: 'document',
    title: 'SQLCipher 本机缓存约定', path: '路标石研发 / 架构 / 本机缓存.md',
    summary: '本地写入先落 SQLCipher，再由出站队列按序同步。',
    status: '已复核', risk: 'normal', updatedAt: '06-18 15:02', sortStamp: 202606181502,
    metricLabel: '4 次修订', metricValue: 4, revisions: 4, reviewed: true,
    badges: ['SQLCipher 本机缓存', '预览沙箱隔离'],
    meta: [
      { label: '所在空间', value: '路标石研发' },
      { label: '修订版本', value: 'v9 · 4 次本周修订' },
      { label: '适用范围', value: '桌面端与浏览器离线演示' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [
      { at: '06-18 15:02', text: '补充待同步队列的状态提示文案' },
      { at: '06-17 11:30', text: '核查失败重试的幂等边界' },
    ],
  }),
  entry({
    id: 'mk-doc-2', workspaceId: 'marker', module: 'document',
    title: '站点沙箱隔离清单', path: '路标石研发 / 安全 / 站点沙箱.md',
    summary: '汇总静态站点脚本源、短链剥离与管理路由封锁规则。',
    status: '待复核', risk: 'high', updatedAt: '06-18 12:48', sortStamp: 202606181248,
    metricLabel: '2 次修订', metricValue: 2, revisions: 2,
    badges: ['CSP 沙箱隔离', '默认拒绝'],
    meta: [
      { label: '所在空间', value: '路标石研发' },
      { label: '修订版本', value: 'v5 · 2 次本周修订' },
      { label: '关联任务', value: '发布检视 · 静态包 CSP 复核' },
      { label: '最近校核', value: '待 LocalOwner 复核' },
    ],
    timeline: [
      { at: '06-18 12:48', text: '补充独立站点主机名校验条目，待复核' },
      { at: '06-16 09:12', text: '整理 SHA-256 与 CSP 基线' },
    ],
  }),
  entry({
    id: 'mk-doc-3', workspaceId: 'marker', module: 'document',
    title: '任务 Story Points 结算口径', path: '路标石研发 / 任务 / 结算口径.md',
    summary: '说明完成结算与负向冲正如何进入趋势与统计。',
    status: '已复核', risk: 'normal', updatedAt: '06-15 17:10', sortStamp: 202606151710,
    metricLabel: '2 次修订', metricValue: 2, revisions: 2, reviewed: true,
    badges: ['结算冲正留痕'],
    meta: [
      { label: '所在空间', value: '路标石研发' },
      { label: '修订版本', value: 'v3 · 2 次本周修订' },
      { label: '适用范围', value: '任务统计与工作台趋势' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [{ at: '06-15 17:10', text: '确认负向冲正不改变历史结算快照' }],
  }),
  entry({
    id: 'mk-task-1', workspaceId: 'marker', module: 'task',
    title: '需求 · 分享口令 TTL 续期提示', path: '任务 / 需求 / 分享 TTL',
    summary: '在到期前给出可执行的续期或暂停入口，保留访问边界说明。',
    status: '已结清', risk: 'normal', updatedAt: '06-18 10:32', sortStamp: 202606181032,
    metricLabel: '+3 SP', metricValue: 3, points: 3,
    badges: ['TTL 保护'],
    meta: [
      { label: '所属项目', value: '路标石研发' },
      { label: 'Story Points', value: '+3 SP（已结清）' },
      { label: '工作流', value: '待复核 → 已结清' },
      { label: '关联模块', value: '外部分享' },
    ],
    timeline: [{ at: '06-18 10:32', text: '结算 +3 SP，提示卡支持续期与暂停' }],
  }),
  entry({
    id: 'mk-task-2', workspaceId: 'marker', module: 'task',
    title: '冲正 · 重复计入的 3 SP', path: '任务 / 结算冲正 / 第 13 轮',
    summary: '需求拆单后父子任务同时结算，保留负向冲正记录。',
    status: '已冲正', risk: 'high', updatedAt: '06-14 14:20', sortStamp: 202606141420,
    metricLabel: '-3 SP', metricValue: -3, points: -3,
    badges: ['结算冲正留痕'],
    meta: [
      { label: '所属项目', value: '结算校准' },
      { label: 'Story Points', value: '-3 SP（冲正）' },
      { label: '冲正原因', value: '父子任务重复结算' },
      { label: '处理人', value: 'LocalOwner' },
    ],
    timeline: [{ at: '06-14 14:20', text: '执行 -3 SP 冲正，保留父子两级记录' }],
  }),
  entry({
    id: 'mk-task-3', workspaceId: 'marker', module: 'task',
    title: '发布检视 · 工作台三栏密度校准', path: '任务 / 发布检视 / 三栏密度',
    summary: '校准 320 / 760 / 1024 / 1440 px 下的列宽与热区。',
    status: '进行中', risk: 'normal', updatedAt: '06-17 09:44', sortStamp: 202606170944,
    metricLabel: '+5 SP', metricValue: 5, points: 5,
    meta: [
      { label: '所属项目', value: '工作台体验' },
      { label: 'Story Points', value: '+5 SP（计划）' },
      { label: '工作流', value: '进行中' },
      { label: '相关规范', value: '界面规范 · 适配与交互' },
    ],
    timeline: [{ at: '06-17 09:44', text: '复核紧凑布局抽屉与键盘焦点顺序' }],
  }),
  entry({
    id: 'mk-site-1', workspaceId: 'marker', module: 'site',
    title: '路标石发布说明', path: 'sites / marker-notes / r9',
    summary: '版本化发布说明站点，保留最近 3 个回滚包。',
    status: '已发布', risk: 'normal', updatedAt: '06-18 08:00', sortStamp: 202606180800,
    metricLabel: 'r9 · 可回滚', metricValue: 9, rollbackReady: true,
    badges: ['CSP 沙箱隔离', '版本化发布包', '独立站点边界'],
    meta: [
      { label: '当前版本', value: 'r9（可回滚至 r8）' },
      { label: '可见性', value: 'Direct Public' },
      { label: '隔离策略', value: 'sandbox allow-scripts，无同源许可' },
      { label: '回滚准备', value: '就绪' },
    ],
    timeline: [{ at: '06-18 08:00', text: '发布 r9，回滚包校验通过' }],
  }),
  entry({
    id: 'mk-site-2', workspaceId: 'marker', module: 'site',
    title: '研发周报快照', path: 'sites / marker-weekly / r4',
    summary: '按周汇总研发进度与发布记录。',
    status: '待回滚', risk: 'attention', updatedAt: '06-16 16:30', sortStamp: 202606161630,
    metricLabel: 'r4 · 待回滚', metricValue: 4, rollbackReady: true,
    badges: ['版本化发布包', 'CSP 沙箱隔离'],
    meta: [
      { label: '当前版本', value: 'r4（待回滚至 r3）' },
      { label: '可见性', value: 'Private' },
      { label: '待办', value: '确认回滚窗口' },
      { label: '回滚准备', value: '回滚包就绪' },
    ],
    timeline: [{ at: '06-16 16:30', text: '标记 r4 待回滚，等待发布窗口' }],
  }),
  entry({
    id: 'mk-share-1', workspaceId: 'marker', module: 'share',
    title: '结算口径摘要（口令）', path: '/share/mk-settlement-v2',
    summary: '单页只读分享，口令与 TTL 48 小时双重保护。',
    status: '生效中', risk: 'normal', updatedAt: '06-17 20:10', sortStamp: 202606172010,
    metricLabel: '口令 + 48h', metricValue: 48, protected: true,
    badges: ['PBKDF2 口令', 'TTL 保护', 'scriptless iframe'],
    meta: [
      { label: '分享层级', value: '单页' },
      { label: '访问保护', value: '口令 + TTL 48 小时' },
      { label: '渲染边界', value: '无脚本 iframe srcdoc' },
      { label: '管理凭据', value: '访客请求剥离管理 Cookie' },
    ],
    timeline: [{ at: '06-17 20:10', text: '启用口令与 48 小时 TTL 保护' }],
  }),
  entry({
    id: 'mk-share-2', workspaceId: 'marker', module: 'share',
    title: '研发周报（只读）', path: '/share/mk-weekly-v1',
    summary: '全工作空间只读分享，仅保留 12 小时临时窗口。',
    status: '生效中', risk: 'attention', updatedAt: '06-18 07:40', sortStamp: 202606180740,
    metricLabel: 'TTL 12 小时', metricValue: 12, protected: false,
    badges: ['TTL 保护', 'scriptless iframe'],
    meta: [
      { label: '分享层级', value: '全工作空间' },
      { label: '访问保护', value: 'TTL 12 小时' },
      { label: '渲染边界', value: '无脚本 iframe srcdoc' },
      { label: '管理凭据', value: '访客请求剥离管理 Cookie' },
    ],
    timeline: [{ at: '06-18 07:40', text: '开启 12 小时临时只读窗口' }],
  }),

  // ── 山脊档案 ────────────────────────────────────────────────────────────
  entry({
    id: 'ar-doc-1', workspaceId: 'archive', module: 'document',
    title: '山脊档案 · 索引与命名', path: '山脊档案 / 索引.md',
    summary: '归档目录命名、版本后缀与保留周期约定。',
    status: '已复核', risk: 'normal', updatedAt: '06-17 11:15', sortStamp: 202606171115,
    metricLabel: '2 次修订', metricValue: 2, revisions: 2, reviewed: true,
    badges: ['预览沙箱隔离'],
    meta: [
      { label: '所在空间', value: '山脊档案' },
      { label: '修订版本', value: 'v6 · 2 次本周修订' },
      { label: '保留周期', value: '长期' },
      { label: '最近校核', value: 'LocalOwner' },
    ],
    timeline: [{ at: '06-17 11:15', text: '复核归档命名后缀清单' }],
  }),
  entry({
    id: 'ar-doc-2', workspaceId: 'archive', module: 'document',
    title: '第 14 轮发布归档说明', path: '山脊档案 / 发布 / 第 14 轮.md',
    summary: '记录 r13 → r14 的差异、回滚包哈希与复核结论。',
    status: '待复核', risk: 'normal', updatedAt: '06-18 09:55', sortStamp: 202606180955,
    metricLabel: '1 次修订', metricValue: 1, revisions: 1,
    badges: ['版本化发布包'],
    meta: [
      { label: '所在空间', value: '山脊档案' },
      { label: '修订版本', value: 'v2 · 1 次本周修订' },
      { label: '关联发布', value: '溪谷路线手册 r14' },
      { label: '最近校核', value: '待 LocalOwner 复核' },
    ],
    timeline: [{ at: '06-18 09:55', text: '写入 r14 归档说明，待最终复核' }],
  }),
  entry({
    id: 'ar-task-1', workspaceId: 'archive', module: 'task',
    title: '归档校验 · 回滚包完整性', path: '任务 / 归档 / 回滚包校验',
    summary: '校验最近 3 个发布包的清单与文件数。',
    status: '已结清', risk: 'normal', updatedAt: '06-16 15:00', sortStamp: 202606161500,
    metricLabel: '+2 SP', metricValue: 2, points: 2,
    meta: [
      { label: '所属项目', value: '山脊归档' },
      { label: 'Story Points', value: '+2 SP（已结清）' },
      { label: '工作流', value: '待复核 → 已结清' },
      { label: '校验范围', value: '最近 3 个版本' },
    ],
    timeline: [{ at: '06-16 15:00', text: '结算 +2 SP，3 个回滚包均通过校验' }],
  }),
  entry({
    id: 'ar-site-1', workspaceId: 'archive', module: 'site',
    title: '山脊观测年表', path: 'sites / ridge-timeline / r2',
    summary: '按季节归档的只读年表页面。',
    status: '已发布', risk: 'normal', updatedAt: '06-10 10:20', sortStamp: 202606101020,
    metricLabel: 'r2 · 可回滚', metricValue: 2, rollbackReady: true,
    badges: ['CSP 沙箱隔离', '版本化发布包'],
    meta: [
      { label: '当前版本', value: 'r2（可回滚至 r1）' },
      { label: '可见性', value: '仅本机预览' },
      { label: '隔离策略', value: 'sandbox allow-scripts，无同源许可' },
      { label: '回滚准备', value: '就绪' },
    ],
    timeline: [{ at: '06-10 10:20', text: '发布 r2 并保留 r1 回滚包' }],
  }),
  entry({
    id: 'ar-share-1', workspaceId: 'archive', module: 'share',
    title: '归档说明（只读）', path: '/share/ar-index-v1',
    summary: '单页只读归档说明，设置 72 小时 TTL。',
    status: '生效中', risk: 'normal', updatedAt: '06-17 14:30', sortStamp: 202606171430,
    metricLabel: 'TTL 72 小时', metricValue: 72, protected: false,
    badges: ['TTL 保护', 'scriptless iframe'],
    meta: [
      { label: '分享层级', value: '单页' },
      { label: '访问保护', value: 'TTL 72 小时' },
      { label: '渲染边界', value: '无脚本 iframe srcdoc' },
      { label: '管理凭据', value: '访客请求剥离管理 Cookie' },
    ],
    timeline: [{ at: '06-17 14:30', text: '开启单页只读分享' }],
  }),
]

const OFFLINE_ENTRY_IDS: Record<string, string[]> = {
  ridge: ['rd-doc-2', 'rd-task-2', 'rd-site-3'],
  marker: ['mk-doc-2', 'mk-task-3', 'mk-site-2'],
  archive: ['ar-doc-2', 'ar-task-1', 'ar-site-1'],
}

export function initialEntries(): StudioEntry[] {
  return BASE_ENTRIES.map(item => structuredClone(item))
}

export function entriesForState(entries: StudioEntry[], workspaceId: string, state: StudioDemoState): StudioEntry[] {
  if (state === 'empty') return []
  return entries
    .filter(item => item.workspaceId === workspaceId)
    .map(item => state === 'offline'
      ? { ...item, pendingSync: (OFFLINE_ENTRY_IDS[workspaceId]?.includes(item.id) ?? false) && !item.synced }
      : { ...item, pendingSync: false })
}

/** 重新进入离线演示时恢复 3 项待同步基线。 */
export function resetOfflineSync(entries: StudioEntry[]) {
  for (const item of entries) item.synced = false
}

export function computeKpis(entries: StudioEntry[]): StudioKpis {
  const docs = entries.filter(item => item.module === 'document')
  const reviewedDocs = docs.filter(item => item.reviewed || item.status === '已复核').length
  const tasks = entries.filter(item => item.module === 'task')
  const sites = entries.filter(item => item.module === 'site')
  const shares = entries.filter(item => item.module === 'share')
  return {
    health: docs.length ? Math.round((reviewedDocs / docs.length) * 100) : 0,
    totalDocs: docs.length,
    reviewedDocs,
    revisionsThisWeek: docs.reduce((sum, item) => sum + item.revisions, 0),
    settledPoints: tasks.filter(item => (item.points ?? 0) > 0 && item.status === '已结清')
      .reduce((sum, item) => sum + (item.points ?? 0), 0),
    reversedPoints: tasks.filter(item => (item.points ?? 0) < 0)
      .reduce((sum, item) => sum + Math.abs(item.points ?? 0), 0),
    plannedPoints: entries.filter(item => (item.points ?? 0) > 0 && item.status !== '已结清')
      .reduce((sum, item) => sum + (item.points ?? 0), 0),
    planCount: entries.filter(item => item.isPlan).length,
    publishedSites: sites.filter(item => item.status === '已发布').length,
    rollbackReady: sites.filter(item => item.status === '已发布' && item.rollbackReady).length,
    activeShares: shares.filter(item => item.status === '生效中').length,
    protectedShares: shares.filter(item => item.status === '生效中' && item.protected).length,
    totalCount: entries.length,
  }
}

/** 确定性伪随机，保证离线演示每次打开读数一致。 */
function seeded(seed: string, index: number): number {
  let hash = 2166136261
  for (let i = 0; i < seed.length; i++) {
    hash ^= seed.charCodeAt(i)
    hash = Math.imul(hash, 16777619)
  }
  hash ^= Math.imul(index + 1, 2654435761)
  hash = Math.imul(hash ^ (hash >>> 15), 2246822507)
  return ((hash >>> 0) % 1000) / 1000
}

const RANGE_CONFIG: Record<TrendRange, { count: number; stepDays: number }> = {
  '7d': { count: 7, stepDays: 1 },
  '30d': { count: 10, stepDays: 3 },
  '90d': { count: 12, stepDays: 8 },
}

function formatDate(offsetDays: number): string {
  const date = new Date(Date.UTC(2026, 5, 18))
  date.setUTCDate(date.getUTCDate() - offsetDays)
  return `${String(date.getUTCMonth() + 1).padStart(2, '0')}-${String(date.getUTCDate()).padStart(2, '0')}`
}

export function buildTrendSeries(
  workspaceId: string,
  range: TrendRange,
  metric: TrendMetric,
  kpis: StudioKpis,
  state: StudioDemoState,
): TrendPoint[] {
  const { count, stepDays } = RANGE_CONFIG[range]
  const base = state === 'empty' ? 0 : state === 'offline' ? 0.55 : 1
  const scale = metric === 'revisions' ? 8 : metric === 'settled' ? 6 : 4
  const seed = `${workspaceId}:${range}:${metric}`
  return Array.from({ length: count }, (_, index) => {
    const daysAgo = (count - 1 - index) * stepDays
    const wave = 0.55 + 0.45 * Math.sin((index + 1.3) * 0.95)
    const value = Math.round((kpis.revisionsThisWeek / 8 + scale * wave) * base
      + (state === 'empty' ? 0 : 1 + seeded(seed, index) * (scale * 0.55)))
    const reversal = metric === 'settled'
      ? (index % 4 === 2 ? Math.round((1 + seeded(seed + 'r', index) * 2) * base) : 0)
      : metric === 'releases'
        ? (index % 5 === 3 ? Math.round((1 + seeded(seed + 'r', index)) * base) : 0)
        : (index % 6 === 4 ? Math.round(seeded(seed + 'r', index) * 2 * base) : 0)
    const unit = TREND_METRICS.find(item => item.key === metric)!.unit
    return {
      key: `${range}-${index}`,
      date: formatDate(daysAgo),
      value,
      reversal: -reversal,
      note: reversal > 0
        ? `${metric === 'settled' ? '负向冲正' : metric === 'releases' ? '回滚或暂停' : '撤销修订'} ${reversal} ${unit}`
        : `正向净变化 +${value} ${unit}`,
    }
  })
}

/** 台账状态文案与图标映射，徽章始终图标 + 文字共同表达。 */
export function statusTone(status: string): 'positive' | 'neutral' | 'warning' | 'danger' {
  if (['已复核', '已结清', '已发布', '生效中'].includes(status)) return 'positive'
  if (['已冲正', '已到期', '高关注'].includes(status)) return 'danger'
  if (['待复核', '待回滚', '已暂停', '修订中', '草稿', '待同步'].includes(status)) return 'warning'
  return 'neutral'
}

export function riskLabel(risk: StudioRisk): string {
  if (risk === 'high') return '高关注'
  if (risk === 'attention') return '需关注'
  return '平稳'
}
