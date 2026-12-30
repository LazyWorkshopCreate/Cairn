<script setup lang="ts">
import 'element-plus/dist/index.css'
import '../element-overrides.css'
import { computed, nextTick, onMounted, ref } from 'vue'
import { RouterLink } from 'vue-router'
import CairnLogo from '../shared/CairnLogo.vue'
import UiIcon, { type UiIconName } from '../shared/UiIcon.vue'
import { layoutState } from '../mobile/layout'
import StudioTrendChart from './StudioTrendChart.vue'
import StudioDistributionChart, { type DistributionSlice } from './StudioDistributionChart.vue'
import StudioInspectorPanel from './StudioInspectorPanel.vue'
import StudioPlanDialog, { type StudioPlanSubmission } from './StudioPlanDialog.vue'
import {
  buildTrendSeries, computeKpis, entriesForState, initialEntries, MODULE_LABELS, MODULE_TABS,
  resetOfflineSync, riskLabel, STATUS_ICONS, statusTone, STUDIO_WORKSPACES, TREND_METRICS,
  type StudioDemoState, type StudioEntry, type StudioModule, type StudioModuleTab,
  type StudioRisk, type StudioSortKey, type TrendMetric, type TrendRange,
} from './studioData'

const workspaceId = ref(STUDIO_WORKSPACES[0].id)
const demoState = ref<StudioDemoState>('normal')
const entries = ref<StudioEntry[]>(initialEntries())
const activeTab = ref<StudioModuleTab>('all')
const chartModule = ref<StudioModule | null>(null)
const query = ref('')
const statusFilter = ref('all')
const riskFilter = ref('all')
const sortKey = ref<StudioSortKey>('updated')
const sortDesc = ref(true)
const selectedId = ref<string | null>(null)
const inspectorOpen = ref(false)
const range = ref<TrendRange>('7d')
const metric = ref<TrendMetric>('settled')
const planOpen = ref(false)
const feedback = ref('')
const openPlanButton = ref<HTMLButtonElement | null>(null)
const ledgerRef = ref<HTMLElement | null>(null)

const workspace = computed(() => STUDIO_WORKSPACES.find(item => item.id === workspaceId.value) ?? STUDIO_WORKSPACES[0])
const workspaceEntries = computed(() => entriesForState(entries.value, workspaceId.value, demoState.value))
const kpis = computed(() => computeKpis(workspaceEntries.value))
const pendingSyncCount = computed(() => workspaceEntries.value.filter(item => item.pendingSync).length)
const selectedEntry = computed(() => workspaceEntries.value.find(item => item.id === selectedId.value) ?? null)
const overlayInspector = computed(() => layoutState.level !== 'wide')
const metricUnit = computed(() => TREND_METRICS.find(item => item.key === metric.value)?.unit ?? '次')

const moduleCounts = computed(() => {
  const counts: Record<StudioModuleTab, number> = {
    all: workspaceEntries.value.length,
    document: 0, task: 0, site: 0, share: 0,
  }
  for (const item of workspaceEntries.value) counts[item.module]++
  return counts
})

const slices = computed<DistributionSlice[]>(() => [
  { module: 'document', label: MODULE_LABELS.document, count: moduleCounts.value.document, color: '#0B6B5F' },
  { module: 'task', label: MODULE_LABELS.task, count: moduleCounts.value.task, color: '#4D958B' },
  { module: 'site', label: MODULE_LABELS.site, count: moduleCounts.value.site, color: '#A3762B' },
  { module: 'share', label: MODULE_LABELS.share, count: moduleCounts.value.share, color: '#6B7280' },
])

const trendPoints = computed(() => buildTrendSeries(
  workspaceId.value, range.value, metric.value, kpis.value, demoState.value,
))

const statusOptions = computed(() => Array.from(new Set(workspaceEntries.value.map(item => item.status))).sort())

const effectiveModule = computed<StudioModuleTab>(() => chartModule.value ?? activeTab.value)
const hasFilters = computed(() => Boolean(
  query.value.trim() || statusFilter.value !== 'all' || riskFilter.value !== 'all'
  || chartModule.value !== null || activeTab.value !== 'all'
  || sortKey.value !== 'updated' || !sortDesc.value,
))

const visibleEntries = computed(() => {
  const needle = query.value.trim().toLowerCase()
  const list = workspaceEntries.value.filter(item => {
    if (effectiveModule.value !== 'all' && item.module !== effectiveModule.value) return false
    if (statusFilter.value !== 'all' && item.status !== statusFilter.value) return false
    if (riskFilter.value !== 'all' && item.risk !== riskFilter.value) return false
    if (needle && ![item.title, item.path, item.summary, item.status, MODULE_LABELS[item.module]]
      .some(text => text.toLowerCase().includes(needle))) return false
    return true
  })
  return list.sort((a, b) => {
    let result = 0
    if (sortKey.value === 'updated') result = a.sortStamp - b.sortStamp
    else if (sortKey.value === 'title') result = a.title.localeCompare(b.title, 'zh-CN')
    else if (sortKey.value === 'status') result = a.status.localeCompare(b.status, 'zh-CN')
    else result = a.metricValue - b.metricValue
    return sortDesc.value ? -result : result
  })
})

function statusIcon(status: string): UiIconName {
  return STATUS_ICONS[status] ?? 'info'
}

function syncDefaultSelection() {
  selectedId.value = layoutState.level === 'wide' ? (visibleEntries.value[0]?.id ?? null) : null
  inspectorOpen.value = false
}

function setDemoState(next: StudioDemoState) {
  demoState.value = next
  if (next === 'offline') resetOfflineSync(entries.value)
  chartModule.value = null
  activeTab.value = 'all'
  statusFilter.value = 'all'
  riskFilter.value = 'all'
  query.value = ''
  if (next === 'empty') {
    selectedId.value = null
    inspectorOpen.value = false
  } else {
    syncDefaultSelection()
  }
  feedback.value = next === 'empty'
    ? '已切换到空态演示：当前空间没有条目，可新建巡检或恢复示例数据。'
    : next === 'offline'
      ? '已切换到离线演示：改动写入本机 SQLCipher 缓存，等待同步。'
      : '已恢复正常演示数据。'
}

function switchWorkspace(id: string) {
  workspaceId.value = id
  chartModule.value = null
  activeTab.value = 'all'
  statusFilter.value = 'all'
  riskFilter.value = 'all'
  query.value = ''
  syncDefaultSelection()
  feedback.value = `已切换到「${STUDIO_WORKSPACES.find(item => item.id === id)?.name ?? ''}」空间。`
}

onMounted(() => {
  syncDefaultSelection()
})

function selectTab(key: StudioModuleTab) {
  activeTab.value = key
  chartModule.value = null
}

function selectChartModule(module: StudioModule | null) {
  chartModule.value = chartModule.value === module ? null : module
  activeTab.value = 'all'
}

function clearFilters() {
  query.value = ''
  statusFilter.value = 'all'
  riskFilter.value = 'all'
  chartModule.value = null
  activeTab.value = 'all'
  sortKey.value = 'updated'
  sortDesc.value = true
}

function selectEntry(entry: StudioEntry) {
  selectedId.value = entry.id
  inspectorOpen.value = true
  feedback.value = ''
}

function findSelected(): StudioEntry | undefined {
  return entries.value.find(item => item.id === selectedId.value)
}

function touchEntry(entry: StudioEntry, text: string) {
  entry.updatedAt = '06-18 16:00'
  entry.sortStamp = 202606181600
  entry.timeline.unshift({ at: '06-18 16:00', text })
}

function onReview() {
  const entry = findSelected()
  if (!entry) return
  entry.reviewed = true
  entry.status = '已复核'
  entry.risk = 'normal'
  entry.revisions += 1
  touchEntry(entry, '标记为已复核，知识库健康度与本周修订同步更新')
  feedback.value = `已标记「${entry.title}」为已复核，健康度已更新。`
}

function onToggleStatus() {
  const entry = findSelected()
  if (!entry) return
  const transitions: Record<StudioModule, Record<string, string>> = {
    document: { 已复核: '待复核', 待复核: '已复核', 修订中: '已复核' },
    task: { 已结清: '进行中', 进行中: '已结清', 待复核: '已结清', 已冲正: '待复核' },
    site: { 已发布: '草稿', 草稿: '已发布', 待回滚: '已发布' },
    share: { 生效中: '已暂停', 已暂停: '生效中', 已到期: '生效中' },
  }
  const next = transitions[entry.module][entry.status] ?? '待复核'
  entry.status = next
  entry.reviewed = next === '已复核' ? true : entry.module === 'document' ? false : entry.reviewed
  touchEntry(entry, `状态切换为「${next}」，KPI 与台账即时重算`)
  feedback.value = `「${entry.title}」已切换为「${next}」，KPI 已刷新。`
}

async function onCopyPath() {
  const entry = findSelected()
  if (!entry) return
  try {
    await navigator.clipboard?.writeText(entry.path)
  } catch {
    // 离线演示环境可能无剪贴板权限，状态提示仍然给出可复制的路径。
  }
  feedback.value = `已复制路径：${entry.path}`
}

function onSync() {
  const entry = findSelected()
  if (!entry) return
  entry.synced = true
  entry.pendingSync = false
  touchEntry(entry, '本机缓存条目已标记为同步完成')
  feedback.value = `「${entry.title}」已同步，剩余待同步 ${pendingSyncCount.value} 项。`
}

function onSyncAll() {
  for (const entry of entries.value) {
    if (entry.workspaceId === workspaceId.value) entry.synced = true
  }
  feedback.value = '本机 SQLCipher 缓存中的待同步条目已全部标记为已同步。'
}

function returnFocus() {
  void nextTick(() => openPlanButton.value?.focus())
}

function onPlanSubmit(plan: StudioPlanSubmission) {
  const stamp = 202606181600
  const boundaries = ['单所有者', '默认拒绝', '本机优先', ...plan.boundaries]
  const created: StudioEntry = {
    id: `plan-${Date.now()}`,
    workspaceId: workspaceId.value,
    module: plan.module,
    title: plan.title,
    path: `巡检计划 / ${plan.targetDate} / ${plan.title}`,
    summary: plan.summary,
    status: '待复核',
    risk: 'attention',
    updatedAt: '06-18 16:00',
    sortStamp: stamp,
    metricLabel: plan.points ? `计划 ${plan.points} SP` : '待巡检',
    metricValue: plan.points,
    points: plan.points,
    revisions: 0,
    pendingSync: demoState.value === 'offline',
    synced: false,
    reviewed: false,
    isPlan: true,
    badges: boundaries,
    meta: [
      { label: '所属空间', value: workspace.value.name },
      { label: '目标日期', value: plan.targetDate },
      { label: '校验范围', value: plan.scope },
      { label: '巡检执行', value: plan.inspector },
      { label: '计划点数', value: `${plan.points} SP` },
      ...(plan.notes ? [{ label: '巡检备注', value: plan.notes }] : []),
    ],
    timeline: [
      { at: '06-18 16:00', text: `创建发布巡检计划，目标日期 ${plan.targetDate}，范围「${plan.scope}」` },
    ],
  }
  entries.value = [created, ...entries.value]
  clearFilters()
  selectedId.value = created.id
  inspectorOpen.value = true
  feedback.value = `已新建发布巡检「${plan.title}」，台账与计数已更新。`
  returnFocus()
}

function onLedgerKeydown(event: KeyboardEvent, index: number) {
  if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
  event.preventDefault()
  const rows = Array.from(ledgerRef.value?.querySelectorAll<HTMLButtonElement>('[data-testid="ledger-row"]') ?? [])
  const next = Math.min(rows.length - 1, Math.max(0, index + (event.key === 'ArrowDown' ? 1 : -1)))
  rows[next]?.focus()
}
</script>

<template>
  <div class="studio" :data-layout="layoutState.level">
    <header class="studio-banner">
      <div class="banner-identity">
        <RouterLink to="/welcome" class="logo-link" aria-label="返回 Cairn 产品介绍"><CairnLogo /></RouterLink>
        <span class="banner-divider" aria-hidden="true" />
        <div class="banner-copy">
          <strong>交互式示例工作台 · 离线演示数据</strong>
          <small>溪谷环线 / 路标石研发 / 山脊档案 · 仅本机虚构数据</small>
        </div>
      </div>

      <div class="banner-actions">
        <div class="state-switch" role="group" aria-label="演示状态">
          <button type="button" data-studio-state="normal" :aria-pressed="demoState === 'normal'"
            :class="{ active: demoState === 'normal' }" @click="setDemoState('normal')">正常</button>
          <button type="button" data-studio-state="empty" :aria-pressed="demoState === 'empty'"
            :class="{ active: demoState === 'empty' }" @click="setDemoState('empty')">空态</button>
          <button type="button" data-studio-state="offline" :aria-pressed="demoState === 'offline'"
            :class="{ active: demoState === 'offline' }" @click="setDemoState('offline')">离线</button>
        </div>
        <RouterLink to="/welcome" class="secondary-button back-link">
          <UiIcon name="back" :size="14" /> 返回产品介绍
        </RouterLink>
        <button ref="openPlanButton" type="button" class="primary-button" data-testid="open-plan-dialog"
          @click="planOpen = true">
          <UiIcon name="add" :size="15" /> 新建发布巡检
        </button>
      </div>
    </header>

    <div class="studio-shell">
      <nav class="studio-rail" aria-label="示例工作空间与模块导航">
        <section class="rail-section">
          <h2 class="section-label">工作空间</h2>
          <div class="workspace-list">
            <button v-for="item in STUDIO_WORKSPACES" :key="item.id" type="button"
              class="workspace-item" :class="{ active: workspaceId === item.id }"
              :aria-current="workspaceId === item.id ? 'true' : undefined"
              @click="switchWorkspace(item.id)">
              <span class="workspace-code" aria-hidden="true">{{ item.code }}</span>
              <span class="workspace-copy">
                <strong>{{ item.name }}</strong>
                <small>{{ item.description }}</small>
              </span>
            </button>
          </div>
        </section>

        <section class="rail-section rail-modules">
          <h2 class="section-label">模块入口</h2>
          <button v-for="tab in MODULE_TABS" :key="tab.key" type="button" class="rail-module"
            :class="{ active: effectiveModule === tab.key }"
            :aria-current="effectiveModule === tab.key ? 'true' : undefined"
            @click="selectTab(tab.key)">
            <UiIcon :name="tab.key === 'all' ? 'layers' : tab.key === 'document' ? 'knowledge'
              : tab.key === 'task' ? 'tasks' : tab.key === 'site' ? 'sites' : 'share'" :size="15" />
            <span>{{ tab.label }}</span>
            <b>{{ moduleCounts[tab.key] }}</b>
          </button>
        </section>

        <section class="rail-boundary">
          <UiIcon name="lock" :size="14" />
          <div>
            <strong>单所有者边界</strong>
            <p>默认拒绝 · 本机优先 · 访客请求剥离管理凭据</p>
          </div>
        </section>
      </nav>

      <main class="studio-main">
        <div class="main-heading">
          <div>
            <span class="eyebrow">工作台态势 / 发布检视台</span>
            <h1>{{ workspace.name }}</h1>
            <p>{{ workspace.description }} · 示例计数与操作实时联动</p>
          </div>
          <p class="live-status" role="status" aria-live="polite">
            {{ feedback || '选择任意台账条目可打开上下文检视面板。' }}
          </p>
        </div>

        <section v-if="demoState === 'offline'" class="offline-banner" role="status">
          <UiIcon name="cloud" :size="18" />
          <div class="offline-copy">
            <strong>{{ pendingSyncCount ? `已保存到本机，待同步 ${pendingSyncCount} 项` : '已保存到本机，全部变更已同步' }}</strong>
            <p>桌面 SQLCipher 本地缓存已启用；离线改动保留在本机，恢复连接后自动进入同步队列。</p>
          </div>
          <button v-if="pendingSyncCount" type="button" class="secondary-button" @click="onSyncAll">
            全部标记已同步
          </button>
        </section>

        <section class="kpi-grid" aria-label="关键指标">
          <article class="kpi-card">
            <div class="kpi-head">
              <span>知识库健康度</span>
              <UiIcon name="knowledge" :size="15" />
            </div>
            <strong class="kpi-value">{{ kpis.health }}<small>%</small></strong>
            <div class="kpi-track" aria-hidden="true"><i :style="{ width: `${kpis.health}%` }" /></div>
            <p class="kpi-sub">{{ kpis.reviewedDocs }} / {{ kpis.totalDocs }} 已复核 · 本周修订
              <b>{{ kpis.revisionsThisWeek }}</b> 次</p>
          </article>

          <article class="kpi-card">
            <div class="kpi-head">
              <span>任务 Story Points 净结算</span>
              <UiIcon name="tasks" :size="15" />
            </div>
            <strong class="kpi-value">{{ kpis.settledPoints - kpis.reversedPoints }}<small> SP</small></strong>
            <p class="kpi-sub">
              <span class="sp-plus">+{{ kpis.settledPoints }} 结清</span>
              <span class="sp-minus">-{{ kpis.reversedPoints }} 冲正</span>
            </p>
            <p class="kpi-foot">巡检计划 <b>{{ kpis.planCount }}</b> 项 · 在途 {{ kpis.plannedPoints }} SP</p>
          </article>

          <article class="kpi-card">
            <div class="kpi-head">
              <span>已发布静态站点</span>
              <UiIcon name="sites" :size="15" />
            </div>
            <strong class="kpi-value">{{ kpis.publishedSites }}<small> 个</small></strong>
            <p class="kpi-sub">回滚准备就绪 <b>{{ kpis.rollbackReady }}</b> / {{ kpis.publishedSites }} 个</p>
            <p class="kpi-foot">版本化发布包 · 沙箱隔离</p>
          </article>

          <article class="kpi-card">
            <div class="kpi-head">
              <span>生效外部分享</span>
              <UiIcon name="share" :size="15" />
            </div>
            <strong class="kpi-value">{{ kpis.activeShares }}<small> 条</small></strong>
            <p class="kpi-sub">口令与 TTL 保护 <b>{{ kpis.protectedShares }}</b> 条</p>
            <p class="kpi-foot">无脚本 iframe · 管理凭据剥离</p>
          </article>
        </section>

        <section class="chart-grid" aria-label="趋势与分布图表">
          <StudioTrendChart v-model:range="range" v-model:metric="metric"
            :points="trendPoints" :unit="metricUnit" :empty="demoState === 'empty'" />
          <StudioDistributionChart :slices="slices" :active="chartModule"
            @select="selectChartModule" />
        </section>

        <section class="ledger-card" aria-label="多模块台账">
          <div class="ledger-tabs" role="tablist" aria-label="台账模块">
            <button v-for="tab in MODULE_TABS" :key="tab.key" type="button" role="tab"
              :aria-selected="effectiveModule === tab.key"
              :class="{ active: effectiveModule === tab.key }"
              @click="selectTab(tab.key)">
              {{ tab.label }} <span class="tab-count">{{ moduleCounts[tab.key] }}</span>
            </button>
          </div>

          <div class="ledger-filters">
            <label class="search-field">
              <UiIcon name="search" :size="15" />
              <span class="sr-only">关键词检索台账</span>
              <input v-model="query" type="search" placeholder="检索标题、路径或摘要…"
                aria-label="关键词检索台账" />
            </label>
            <select v-model="statusFilter" aria-label="按状态筛选">
              <option value="all">全部状态</option>
              <option v-for="status in statusOptions" :key="status" :value="status">{{ status }}</option>
            </select>
            <select v-model="riskFilter" aria-label="按风险筛选">
              <option value="all">全部风险</option>
              <option value="normal">平稳</option>
              <option value="attention">需关注</option>
              <option value="high">高关注</option>
            </select>
            <select v-model="sortKey" aria-label="排序字段">
              <option value="updated">按最近活动</option>
              <option value="title">按标题</option>
              <option value="status">按状态</option>
              <option value="metric">按指标值</option>
            </select>
            <button type="button" class="secondary-button sort-dir" :aria-label="sortDesc ? '当前降序，点击改为升序' : '当前升序，点击改为降序'"
              @click="sortDesc = !sortDesc">
              <UiIcon name="down" :size="14" :class="{ 'is-asc': !sortDesc }" />
              {{ sortDesc ? '降序' : '升序' }}
            </button>
            <button type="button" class="text-button" :disabled="!hasFilters" @click="clearFilters">
              <UiIcon name="close" :size="14" /> 清除筛选
            </button>
          </div>

          <div v-if="chartModule || query.trim() || statusFilter !== 'all' || riskFilter !== 'all'" class="filter-chips">
            <button v-if="chartModule" type="button" class="filter-chip" data-testid="chart-filter-chip"
              @click="chartModule = null">
              <UiIcon name="board" :size="12" /> 图表筛选：{{ MODULE_LABELS[chartModule] }}
              <UiIcon name="close" :size="12" />
            </button>
            <button v-if="query.trim()" type="button" class="filter-chip" @click="query = ''">
              关键词：{{ query.trim() }} <UiIcon name="close" :size="12" />
            </button>
            <button v-if="statusFilter !== 'all'" type="button" class="filter-chip" @click="statusFilter = 'all'">
              状态：{{ statusFilter }} <UiIcon name="close" :size="12" />
            </button>
            <button v-if="riskFilter !== 'all'" type="button" class="filter-chip" @click="riskFilter = 'all'">
              风险：{{ riskLabel(riskFilter as StudioRisk) }} <UiIcon name="close" :size="12" />
            </button>
          </div>

          <div class="ledger-result-bar">
            <span>共 <b>{{ visibleEntries.length }}</b> 条台账条目</span>
            <span v-if="pendingSyncCount && demoState === 'offline'">本机待同步 {{ pendingSyncCount }} 项</span>
          </div>

          <div v-if="visibleEntries.length" ref="ledgerRef" class="ledger-list" role="group" aria-label="台账条目列表">
            <div class="ledger-head" aria-hidden="true">
              <span>名称与路径</span>
              <span class="col-module">模块</span>
              <span>状态</span>
              <span class="col-risk">风险</span>
              <span class="col-metric">指标</span>
              <span class="col-time">最近活动</span>
            </div>
            <button v-for="(item, index) in visibleEntries" :key="item.id" type="button"
              class="ledger-row" :class="{ selected: selectedId === item.id }"
              :data-testid="'ledger-row'" :data-entry-id="item.id"
              :aria-pressed="selectedId === item.id"
              :aria-current="selectedId === item.id ? 'true' : undefined"
              @click="selectEntry(item)" @keydown="onLedgerKeydown($event, index)">
              <span class="col-main">
                <span class="row-icon" :class="`module-${item.module}`">
                  <UiIcon :name="item.module === 'document' ? 'file' : item.module === 'task' ? 'tasks'
                    : item.module === 'site' ? 'sites' : 'share'" :size="15" />
                </span>
                <span class="row-copy">
                  <strong>{{ item.title }}</strong>
                  <small>{{ item.path }}</small>
                </span>
              </span>
              <span class="col-module row-muted">{{ MODULE_LABELS[item.module] }}</span>
              <span class="row-status">
                <span class="mini-badge" :class="`tone-${statusTone(item.status)}`">
                  <UiIcon :name="statusIcon(item.status)" :size="12" /> {{ item.status }}
                </span>
              </span>
              <span class="col-risk row-muted">
                <span class="risk-text" :class="`risk-${item.risk}`">{{ riskLabel(item.risk) }}</span>
              </span>
              <span class="col-metric row-metric">{{ item.metricLabel }}</span>
              <span class="col-time row-time">{{ item.updatedAt }}</span>
              <span v-if="item.pendingSync" class="row-sync"><UiIcon name="cloud" :size="12" /> 待同步</span>
            </button>
          </div>

          <div v-else class="ledger-empty">
            <svg width="72" height="56" viewBox="0 0 72 56" fill="none" aria-hidden="true">
              <path d="M12 46h48M18 46c0-7 7-12 18-12s18 5 18 12" stroke="#c6d8d2" stroke-width="1.6" />
              <path d="M24 34c0-5 5-8 12-8s12 3 12 8" stroke="#9ab9b0" stroke-width="1.6" />
              <path d="M30 26c0-3.5 2.7-6 6-6s6 2.5 6 6" stroke="#0b6b5f" stroke-width="1.6" />
              <path d="M36 8v5M22 12l3 4M50 12l-3 4" stroke="#d8760a" stroke-width="1.6" stroke-linecap="round" />
            </svg>
            <template v-if="demoState === 'empty'">
              <h3>当前空间尚无内容</h3>
              <p>这是空态演示。你可以新建一份发布巡检计划，或恢复示例数据体验完整联动。</p>
              <div class="empty-actions">
                <button type="button" class="primary-button" @click="planOpen = true">
                  <UiIcon name="add" :size="15" /> 新建发布巡检
                </button>
                <button type="button" class="secondary-button" @click="setDemoState('normal')">恢复示例数据</button>
              </div>
            </template>
            <template v-else>
              <h3>没有匹配的台账条目</h3>
              <p>调整关键词、状态或风险筛选，或清除全部筛选条件。</p>
              <button type="button" class="secondary-button" @click="clearFilters">
                <UiIcon name="close" :size="14" /> 清除筛选
              </button>
            </template>
          </div>
        </section>
      </main>

      <StudioInspectorPanel class="studio-inspector" :entry="selectedEntry"
        :workspace-name="workspace.name" :demo-state="demoState" :overlay="overlayInspector"
        :open="inspectorOpen" :feedback="feedback" @review="onReview" @toggle-status="onToggleStatus"
        @copy-path="onCopyPath" @sync="onSync" @close="inspectorOpen = false" />
    </div>

    <StudioPlanDialog v-model:open="planOpen" @submit="onPlanSubmit" @done="returnFocus" />
  </div>
</template>

<style scoped>
.studio {
  min-height: var(--app-height, 100dvh);
  background: var(--canvas);
  color: var(--ink);
  font-variant-numeric: tabular-nums;
}

.studio :where(button, [tabindex], input, select, textarea, a):focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

/* ── 顶部演示横幅 ───────────────────────────────────────────────────────── */
.studio-banner {
  position: sticky;
  top: 0;
  z-index: 20;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px 16px;
  padding: 8px 16px max(8px, var(--safe-top, 0px));
  padding-left: max(16px, var(--safe-left, 0px));
  padding-right: max(16px, var(--safe-right, 0px));
  background: var(--surface);
  border-bottom: 1px solid var(--line);
}

.banner-identity,
.banner-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 12px;
  min-width: 0;
}

.logo-link { display: inline-flex; align-items: center; flex: none; }
.banner-divider { width: 1px; height: 22px; background: var(--line); }
.banner-copy { display: grid; min-width: 0; }
.banner-copy strong { font-size: 13px; font-weight: 650; color: var(--ink); }
.banner-copy small { font-size: 11px; color: var(--muted); }

.state-switch {
  display: inline-flex;
  padding: 2px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--canvas);
}

.state-switch button {
  min-height: 28px;
  padding: 2px 10px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  transition: background-color var(--ease-control, 160ms ease), color var(--ease-control, 160ms ease);
}

.state-switch button:hover { color: var(--accent); }
.state-switch button.active {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: var(--refined-shadow, 0 1px 2px rgba(16, 24, 40, .05));
}

.back-link {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  text-decoration: none;
  font-size: 12px;
}

.banner-actions .primary-button {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}

/* ── 三栏外壳 ───────────────────────────────────────────────────────────── */
.studio-shell {
  display: grid;
  grid-template-columns: 212px minmax(0, 1fr) 304px;
  align-items: start;
  gap: 12px;
  max-width: 1680px;
  margin: auto;
  padding: 12px max(16px, var(--safe-right, 0px)) 24px max(16px, var(--safe-left, 0px));
}

.studio-rail {
  position: sticky;
  top: 68px;
  display: grid;
  gap: 12px;
  min-width: 0;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  padding: 12px 10px;
}

.rail-section h2 { padding: 0 6px; }
.workspace-list { display: grid; gap: 3px; }

.workspace-item {
  display: grid;
  grid-template-columns: 28px minmax(0, 1fr);
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 40px;
  padding: 5px 7px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  text-align: left;
  color: var(--ink-2);
  transition: background-color var(--ease-control, 160ms ease), border-color var(--ease-control, 160ms ease);
}

.workspace-item:hover { background: var(--accent-wash); }
.workspace-item.active {
  background: var(--accent-soft);
  border-color: #cfe2dc;
  color: var(--accent);
  box-shadow: inset 2px 0 0 var(--accent);
}

.workspace-code {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 6px;
  background: var(--canvas);
  border: 1px solid var(--line);
  color: var(--ink-2);
  font-size: 10px;
  font-weight: 700;
}

.workspace-item.active .workspace-code {
  background: var(--accent);
  border-color: var(--accent);
  color: #fff;
}

.workspace-copy { min-width: 0; display: grid; }
.workspace-copy strong { font-size: 12.5px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.workspace-copy small { font-size: 10.5px; color: var(--muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.workspace-item.active .workspace-copy small { color: var(--ink-2); }

.rail-modules { border-top: 1px solid var(--line-soft, #eff1f2); padding-top: 10px; }
.rail-module {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 32px;
  padding: 4px 8px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12.5px;
  text-align: left;
}

.rail-module svg { color: var(--muted); flex: none; }
.rail-module span { flex: 1; min-width: 0; }
.rail-module b { color: var(--muted); font-weight: 600; }
.rail-module:hover { background: var(--accent-wash); }
.rail-module.active { background: var(--accent-soft); color: var(--accent); font-weight: 650; }
.rail-module.active svg,
.rail-module.active b { color: var(--accent); }

.rail-boundary {
  display: flex;
  gap: 7px;
  padding: 9px;
  border-radius: 6px;
  background: var(--sidebar);
  border: 1px solid var(--line-soft, #eff1f2);
  color: var(--ink-2);
}

.rail-boundary svg { color: var(--accent); flex: none; margin-top: 2px; }
.rail-boundary strong { font-size: 11.5px; }
.rail-boundary p { margin: 2px 0 0; color: var(--muted); font-size: 10.5px; line-height: 1.5; }

/* ── 中部主区 ───────────────────────────────────────────────────────────── */
.studio-main { min-width: 0; display: grid; align-content: start; gap: 12px; }

.main-heading {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 16px;
}

.main-heading h1 { margin: 2px 0 0; font-size: 18px; font-weight: 700; letter-spacing: -.015em; }
.main-heading p { margin: 2px 0 0; color: var(--muted); font-size: 11.5px; }
.live-status {
  max-width: 420px;
  margin: 0 !important;
  color: var(--accent) !important;
  font-weight: 600;
  text-align: right;
}

.offline-banner {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px 12px;
  padding: 10px 12px;
  border: 1px solid #ecd79f;
  border-radius: 8px;
  background: var(--warning-surface);
  color: var(--warning-ink);
}

.offline-banner > svg { flex: none; }
.offline-copy { flex: 1; min-width: 180px; }
.offline-copy strong { font-size: 12.5px; }
.offline-copy p { margin: 2px 0 0; font-size: 11px; line-height: 1.5; }
.offline-banner .secondary-button { min-height: 30px; padding: 3px 9px; font-size: 11.5px; }

/* ── 4 张 KPI ───────────────────────────────────────────────────────────── */
.kpi-grid {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 10px;
}

.kpi-card {
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 12px;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
}

.kpi-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
}

.kpi-head svg { color: var(--accent); flex: none; }

.kpi-value {
  font-size: 25px;
  line-height: 1.15;
  font-weight: 700;
  color: var(--ink);
  font-variant-numeric: tabular-nums;
}

.kpi-value small { font-size: 12px; font-weight: 600; color: var(--ink-2); }
.kpi-track { height: 4px; border-radius: 999px; background: var(--line); overflow: hidden; }
.kpi-track i { display: block; height: 100%; border-radius: inherit; background: var(--accent); transition: width var(--ease-control, 160ms ease); }
.kpi-sub,
.kpi-foot {
  margin: 0;
  color: var(--ink-2);
  font-size: 11px;
  line-height: 1.45;
  font-variant-numeric: tabular-nums;
}
.kpi-sub b,
.kpi-foot b { color: var(--ink); }
.kpi-foot { color: var(--muted); }
.sp-plus { color: var(--accent); font-weight: 650; margin-right: 6px; }
.sp-minus { color: var(--danger); font-weight: 650; }

.chart-grid {
  display: grid;
  grid-template-columns: minmax(0, 1.45fr) minmax(0, 1fr);
  gap: 10px;
}

/* ── 台账 ───────────────────────────────────────────────────────────────── */
.ledger-card {
  min-width: 0;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  overflow: hidden;
}

.ledger-tabs {
  display: flex;
  gap: 2px;
  padding: 0 10px;
  border-bottom: 1px solid var(--line);
  overflow-x: auto;
}

.ledger-tabs button {
  flex: none;
  min-height: 38px;
  padding: 6px 11px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--muted);
  font-size: 12.5px;
  transition: color var(--ease-control, 160ms ease), border-color var(--ease-control, 160ms ease);
}

.ledger-tabs button:hover { color: var(--accent); }
.ledger-tabs button.active { color: var(--accent); border-bottom-color: var(--accent); font-weight: 650; }
.tab-count { margin-left: 4px; font-size: 10.5px; font-variant-numeric: tabular-nums; color: var(--muted); }
.ledger-tabs button.active .tab-count { color: var(--accent); }

.ledger-filters {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  padding: 10px;
  border-bottom: 1px solid var(--line-soft, #eff1f2);
}

.search-field {
  position: relative;
  display: flex;
  align-items: center;
  flex: 1 1 190px;
  min-width: 0;
  margin: 0;
}

.search-field > svg {
  position: absolute;
  left: 9px;
  color: var(--muted);
  pointer-events: none;
}

.search-field input {
  width: 100%;
  min-height: 32px;
  padding-left: 30px;
  font-size: 12.5px;
}

.ledger-filters select {
  min-height: 32px;
  height: 32px;
  font-size: 12px;
  max-width: 132px;
}

.ledger-filters .sort-dir,
.ledger-filters .text-button {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  min-height: 32px;
  padding: 3px 9px;
  font-size: 12px;
  white-space: nowrap;
}

.filter-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  padding: 8px 10px 0;
}

.filter-chip {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 26px;
  padding: 2px 8px;
  border: 1px solid #cfe2dc;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.filter-chip:hover { background: #dfece8; }

.ledger-result-bar {
  display: flex;
  justify-content: space-between;
  gap: 8px;
  padding: 8px 12px 6px;
  color: var(--muted);
  font-size: 11px;
}

.ledger-result-bar b { color: var(--ink); }

.ledger-head,
.ledger-row {
  display: grid;
  grid-template-columns: minmax(0, 2.5fr) 80px 88px 72px 92px 70px;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
}

.ledger-head {
  min-height: 28px;
  border-top: 1px solid var(--line-soft, #eff1f2);
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 10.5px;
  font-weight: 650;
}

.ledger-list { display: grid; }

.ledger-row {
  position: relative;
  width: 100%;
  min-height: 42px;
  border: 0;
  border-bottom: 1px solid var(--line-soft, #eff1f2);
  background: var(--surface);
  color: var(--ink);
  text-align: left;
  font-size: 12px;
  transition: background-color var(--ease-control, 160ms ease);
}

.ledger-row:last-child { border-bottom: 0; }
.ledger-row:hover { background: var(--accent-wash); }
.ledger-row.selected {
  background: var(--accent-soft);
  box-shadow: inset 2px 0 0 var(--accent);
}

.col-main {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.row-icon {
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  flex: none;
  border-radius: 6px;
  background: var(--canvas);
  border: 1px solid var(--line);
  color: var(--accent);
}

.row-icon.module-task { color: #4d958b; }
.row-icon.module-site { color: #a3762b; }
.row-icon.module-share { color: var(--ink-2); }

.row-copy { min-width: 0; display: grid; gap: 1px; }
.row-copy strong {
  font-size: 12.5px;
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.row-copy small {
  color: var(--muted);
  font-size: 10.5px;
  font-family: "Cascadia Code", Consolas, monospace;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.row-muted { color: var(--ink-2); font-size: 11.5px; }
.row-metric { color: var(--ink); font-weight: 600; font-size: 11.5px; white-space: nowrap; }
.row-time { color: var(--muted); font-size: 11px; white-space: nowrap; }
.risk-text.risk-attention { color: var(--warning-ink); font-weight: 600; }
.risk-text.risk-high { color: var(--danger); font-weight: 650; }

.mini-badge {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  padding: 2px 6px;
  border-radius: 999px;
  font-size: 10.5px;
  font-weight: 650;
  white-space: nowrap;
}

.mini-badge.tone-positive { background: var(--accent-soft); color: var(--accent); }
.mini-badge.tone-neutral { background: #f3f4f6; color: var(--ink-2); }
.mini-badge.tone-warning { background: var(--warning-surface); color: var(--warning-ink); }
.mini-badge.tone-danger { background: var(--error-surface); color: var(--error-ink); }

.row-sync {
  position: absolute;
  right: 10px;
  top: 2px;
  display: inline-flex;
  align-items: center;
  gap: 3px;
  padding: 0 5px;
  border-radius: 4px;
  background: var(--warning-surface);
  color: var(--warning-ink);
  font-size: 9.5px;
  font-weight: 650;
}

.ledger-empty {
  display: grid;
  justify-items: center;
  text-align: center;
  gap: 8px;
  padding: 32px 20px 36px;
  color: var(--muted);
}

.ledger-empty h3 { margin: 4px 0 0; color: var(--ink); font-size: 15px; }
.ledger-empty p { margin: 0; max-width: 380px; font-size: 12px; line-height: 1.6; }
.empty-actions { display: flex; flex-wrap: wrap; justify-content: center; gap: 8px; margin-top: 6px; }
.empty-actions button { display: inline-flex; align-items: center; gap: 5px; }

.studio-inspector {
  position: sticky;
  top: 68px;
  max-height: calc(100dvh - 84px);
}

/* ── 紧凑密度 token（由 @media 与 layoutState 双路径触发） ───────────────── */
.studio[data-layout="compact"] {
  --studio-switch-h: 44px;
  --studio-tab-h: 44px;
  --studio-input-h: 44px;
  --studio-row-h: 56px;
  --studio-chip-h: 32px;
  --studio-btn-h: 48px;
  --studio-workspace-h: 44px;
}

.state-switch button { min-height: var(--studio-switch-h, 28px); }
.back-link,
.banner-actions .primary-button { min-height: var(--studio-btn-h, 34px); }
.ledger-tabs button { min-height: var(--studio-tab-h, 38px); }
.search-field input { min-height: var(--studio-input-h, 32px); }
.ledger-filters select { min-height: var(--studio-input-h, 32px); height: var(--studio-input-h, 32px); }
.ledger-filters .sort-dir,
.ledger-filters .text-button { min-height: var(--studio-input-h, 32px); }
.filter-chip { min-height: var(--studio-chip-h, 26px); }
.ledger-row { min-height: var(--studio-row-h, 42px); }
.workspace-item { min-height: var(--studio-workspace-h, 40px); }
.sort-dir svg.is-asc { transform: rotate(180deg); }

/* ── 中屏：双栏 + 检视抽屉 ──────────────────────────────────────────────── */
@media (max-width: 1023px) {
  .studio-shell { grid-template-columns: 188px minmax(0, 1fr); }
  .studio-inspector { position: static; max-height: none; display: contents; }
  .kpi-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .chart-grid { grid-template-columns: 1fr; }
  .ledger-head,
  .ledger-row { grid-template-columns: minmax(0, 2.2fr) 78px 88px 72px 68px; }
  .col-time { display: none; }
}

/* ── 紧凑：单列、44px 热区、检视底栏 ───────────────────────────────────── */
@media (max-width: 760px) {
  .studio {
    --studio-switch-h: 44px;
    --studio-tab-h: 44px;
    --studio-input-h: 44px;
    --studio-row-h: 56px;
    --studio-chip-h: 32px;
    --studio-btn-h: 48px;
    --studio-workspace-h: 44px;
  }
  .studio-banner { padding: 8px 12px; gap: 8px; }
  .banner-identity { gap: 8px; }
  .banner-copy strong { font-size: 12.5px; }
  .banner-copy small { display: none; }
  .state-switch button { padding: 4px 12px; font-size: 14px; }
  .back-link,
  .banner-actions .primary-button { font-size: 14px; }
  .studio-shell {
    display: flex;
    flex-direction: column;
    padding: 8px 12px max(24px, var(--safe-bottom, 0px));
    gap: 10px;
  }
  .studio-rail {
    position: static;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 8px;
  }
  .rail-section h2,
  .rail-modules,
  .rail-boundary { display: none; }
  .workspace-list { display: flex; gap: 6px; overflow-x: auto; width: 100%; }
  .workspace-item {
    flex: 0 0 auto;
    width: auto;
    grid-template-columns: auto auto;
    padding: 4px 10px 4px 6px;
    border-color: var(--line);
  }
  .workspace-copy small { display: none; }
  .workspace-copy strong { font-size: 13px; }
  .main-heading { align-items: flex-start; }
  .main-heading h1 { font-size: 16px; }
  .live-status { text-align: left; }
  .kpi-card { padding: 10px 12px; }
  .kpi-value { font-size: 22px; }
  .ledger-tabs button { font-size: 14px; }
  .ledger-filters input,
  .ledger-filters select { font-size: 16px; }
  .ledger-filters select { max-width: none; flex: 1 1 120px; }
  .ledger-filters .sort-dir,
  .ledger-filters .text-button { font-size: 14px; }
  .ledger-head { display: none; }
  .ledger-row {
    grid-template-columns: minmax(0, 1fr) auto;
    grid-template-rows: auto auto;
    padding: 8px 10px;
    gap: 4px 8px;
  }
  .col-main { grid-column: 1 / -1; }
  .row-copy strong { font-size: 14px; white-space: normal; }
  .col-module,
  .col-risk,
  .row-metric { display: none; }
  .row-status { grid-column: 1; }
  .row-time { display: block; grid-column: 2; text-align: right; }
  .row-sync { top: 6px; }
  .offline-banner .secondary-button { min-height: 44px; }
  .studio :where(input, select, textarea) { font-size: 16px; }
  .studio-inspector { position: static; display: contents; }
}

.studio[data-layout="compact"] .studio-shell { display: flex; flex-direction: column; }
.studio[data-layout="compact"] .studio-rail { position: static; display: flex; flex-wrap: wrap; }
.studio[data-layout="compact"] .rail-section h2,
.studio[data-layout="compact"] .rail-modules,
.studio[data-layout="compact"] .rail-boundary { display: none; }
.studio[data-layout="compact"] .workspace-list { display: flex; gap: 6px; overflow-x: auto; width: 100%; }
.studio[data-layout="compact"] .workspace-item { flex: 0 0 auto; width: auto; }
.studio[data-layout="compact"] .workspace-copy small { display: none; }
.studio[data-layout="compact"] .kpi-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
.studio[data-layout="compact"] .chart-grid { grid-template-columns: 1fr; }
.studio[data-layout="compact"] .ledger-head { display: none; }
.studio[data-layout="compact"] .ledger-row {
  grid-template-columns: minmax(0, 1fr) auto;
  grid-template-rows: auto auto;
  padding: 8px 10px;
  gap: 4px 8px;
}
.studio[data-layout="compact"] .col-main { grid-column: 1 / -1; }
.studio[data-layout="compact"] .col-module,
.studio[data-layout="compact"] .col-risk,
.studio[data-layout="compact"] .row-metric { display: none; }
.studio[data-layout="compact"] .row-status { grid-column: 1; }
.studio[data-layout="compact"] .row-time { display: block; grid-column: 2; text-align: right; }
.studio[data-layout="compact"] .studio :where(input, select, textarea) { font-size: 16px; }
.studio[data-layout="compact"] .studio-inspector { position: static; display: contents; }

@media (max-width: 359px) {
  .kpi-grid { grid-template-columns: 1fr; }
  .banner-copy strong { font-size: 11.5px; }
}
</style>
