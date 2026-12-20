<script setup lang="ts">
import { randomUuid } from '../shared/uuid'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import AnalyticsOverviewView from './AnalyticsOverviewView.vue'
import {
  createFromTemplate,
  errorText,
  getTemplates,
  label,
  listDefinitions,
  statusOf,
  timeText,
  type Card,
  type DashboardRun,
  type DashboardTemplate,
  type DefinitionKind,
  type ReportTemplate,
  type Spec,
  type Summary,
  type TemplatesCatalog,
} from './analyticsApi'

type CatalogTab = 'overview' | DefinitionKind | 'templates'

const DEFAULT_DASHBOARD_PRESETS = [
  { key: 'weekly-delivery-overview', name: '研发交付周会总览' },
  { key: 'workload-and-burn-tracker', name: '工作量与消耗追踪看板' },
  { key: 'release-quality-monitor', name: '发布质量与运维效能看板' },
] as const

const props = defineProps<{
  scope: string
  writable: boolean
  kind?: DefinitionKind
  initialTab?: CatalogTab
  permissionRevision?: number
}>()

const emit = defineEmits<{
  navigate: [kind: DefinitionKind, id?: string]
  create: [kind: DefinitionKind, seed?: { name: string; spec?: Spec; cards?: Card[] }]
  'open-template': [kind: DefinitionKind, templateKey: string]
  'permission-error': []
}>()

const compact = computed(() => layoutState.level === 'compact')
const active = ref<CatalogTab>(props.initialTab ?? props.kind ?? 'overview')
const overviewPreset = ref<string>(DEFAULT_DASHBOARD_PRESETS[0].key)
const overviewDashboard = ref<DashboardRun>()
const overviewRefreshNonce = ref(0)
const search = ref('')
const applied = ref('')
const rows = ref<Summary[]>([])
const templates = ref<TemplatesCatalog | null>(null)
const cursor = ref('')
const error = ref('')
const busy = ref(false)
const creatingKey = ref('')
let generation = 0
const templateReqIds = new Map<string, string>()

watch(search, (value, _, onCleanup) => {
  if (active.value === 'overview') return
  const id = setTimeout(() => {
    const trimmed = value.trim()
    if (trimmed !== applied.value) {
      applied.value = trimmed
      if (active.value === 'reports' || active.value === 'dashboards') void load()
    }
  }, 220)
  onCleanup(() => clearTimeout(id))
})

const filteredDashboards = computed<DashboardTemplate[]>(() => {
  const list = templates.value?.dashboardTemplates ?? []
  const q = applied.value.toLowerCase()
  if (!q) return list
  return list.filter(
    d => d.name.toLowerCase().includes(q) || d.description.toLowerCase().includes(q) || d.category.toLowerCase().includes(q),
  )
})

const filteredReports = computed<ReportTemplate[]>(() => {
  const list = templates.value?.reportTemplates ?? []
  const q = applied.value.toLowerCase()
  if (!q) return list
  return list.filter(
    r => r.name.toLowerCase().includes(q) || r.description.toLowerCase().includes(q) || r.category.toLowerCase().includes(q),
  )
})

const primaryAction = computed<{ label: string; kind: DefinitionKind } | null>(() => {
  if (active.value === 'overview' || active.value === 'dashboards') {
    return props.writable ? { label: '新建仪表盘', kind: 'dashboards' } : null
  }
  if (active.value === 'reports') {
    return { label: props.writable ? '新建报表' : '临时报表预览', kind: 'reports' }
  }
  return props.writable ? { label: '新建报表', kind: 'reports' } : { label: '临时报表预览', kind: 'reports' }
})

async function load(more = false) {
  if (active.value === 'overview') {
    busy.value = false
    return
  }
  const seq = ++generation
  busy.value = true
  error.value = ''
  if (active.value === 'templates') {
    try {
      const data = await getTemplates(props.scope)
      if (seq !== generation) return
      templates.value = data
    } catch (err) {
      if (seq !== generation) return
      error.value = errorText(err)
      if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
    } finally {
      if (seq === generation) busy.value = false
    }
    return
  }

  if (!more) {
    rows.value = []
    cursor.value = ''
  }
  try {
    const page = await listDefinitions(props.scope, active.value, applied.value, more ? cursor.value : '')
    if (seq !== generation) return
    rows.value = more ? rows.value.concat(page.items) : page.items
    cursor.value = page.nextCursor ?? ''
  } catch (err) {
    if (seq !== generation) return
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) {
      rows.value = []
      emit('permission-error')
    }
  } finally {
    if (seq === generation) busy.value = false
  }
}

function searchNow() {
  applied.value = search.value.trim()
  if (active.value === 'reports' || active.value === 'dashboards') void load()
}

function select(tab: CatalogTab) {
  if (active.value === tab) return
  active.value = tab
  search.value = ''
  applied.value = ''
  error.value = ''
  if (tab === 'overview') return
  if (tab === 'templates') {
    void load()
  } else {
    void load()
  }
}

async function quickCreateFromTemplate(kind: DefinitionKind, templateKey: string) {
  if (!props.writable || creatingKey.value) return
  const key = `${kind}:${templateKey}`
  creatingKey.value = key
  error.value = ''
  let reqId = templateReqIds.get(key)
  if (!reqId) {
    reqId = randomUuid()
    templateReqIds.set(key, reqId)
  }
  try {
    const receipt = await createFromTemplate(props.scope, kind, templateKey, reqId)
    templateReqIds.delete(key)
    const id = receipt.reportId ?? receipt.dashboardId
    if (id) emit('navigate', kind, id)
  } catch (err) {
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
  } finally {
    creatingKey.value = ''
  }
}

function customizeOverview() {
  const dash = overviewDashboard.value
  if (!dash?.cards.length) return
  emit('create', 'dashboards', {
    name: dash.name ?? '',
    cards: dash.cards
      .filter(c => !!c.spec)
      .map(c => ({
        clientKey: randomUuid(),
        title: c.title ?? c.reportName,
        newReport: {
          name: c.reportName,
          spec: JSON.parse(JSON.stringify(c.spec)),
        },
      })),
  })
}

function customizeReportTemplate(tpl: ReportTemplate) {
  emit('create', 'reports', {
    name: tpl.name,
    spec: JSON.parse(JSON.stringify(tpl.spec)),
  })
}

function customizeDashboardTemplate(tpl: DashboardTemplate) {
  emit('create', 'dashboards', {
    name: tpl.name,
    cards: tpl.cards.map(c => ({
      clientKey: randomUuid(),
      title: c.title,
      newReport: {
        name: c.reportName,
        spec: JSON.parse(JSON.stringify(c.spec)),
      },
    })),
  })
}

watch(
  () => [props.scope, props.kind, props.initialTab] as const,
  () => {
    active.value = props.initialTab ?? props.kind ?? 'overview'
    search.value = ''
    applied.value = ''
    templateReqIds.clear()
    if (active.value !== 'overview') void load()
  },
  { immediate: true },
)

watch(() => props.permissionRevision, () => {
  if (active.value !== 'overview') void load()
})

onBeforeUnmount(() => {
  generation++
})
</script>

<template>
  <section class="catalog" :class="{ 'is-compact': compact }" aria-label="统计分析">
    <div class="catalog-toolbar" role="toolbar" aria-label="统计分析工具栏">
      <div class="toolbar-left">
        <button
          v-if="primaryAction"
          type="button"
          class="primary-button create-btn"
          @click="emit('create', primaryAction.kind)"
        >
          {{ primaryAction.label }}
        </button>

        <div class="switch" role="group" aria-label="分析视图">
          <button type="button" class="seg-btn" :aria-pressed="active === 'overview'" @click="select('overview')">
            默认仪表盘
          </button>
          <button type="button" class="seg-btn" :aria-pressed="active === 'dashboards'" @click="select('dashboards')">
            仪表盘
          </button>
          <button type="button" class="seg-btn" :aria-pressed="active === 'reports'" @click="select('reports')">
            报表
          </button>
          <button type="button" class="seg-btn" :aria-pressed="active === 'templates'" @click="select('templates')">
            内置模板
          </button>
        </div>

        <select
          v-if="active === 'overview'"
          v-model="overviewPreset"
          class="filter-select active"
          aria-label="默认看板预设"
        >
          <option v-for="preset in DEFAULT_DASHBOARD_PRESETS" :key="preset.key" :value="preset.key">
            看板：{{ preset.name }}
          </option>
        </select>
      </div>

      <div class="toolbar-right">
        <template v-if="active === 'overview'">
          <button
            type="button"
            class="filter-pill-btn"
            @click="overviewRefreshNonce++"
          >
            刷新
          </button>
          <button
            v-if="writable"
            type="button"
            class="filter-pill-btn"
            :disabled="!!creatingKey"
            @click="quickCreateFromTemplate('dashboards', overviewPreset)"
          >
            {{ creatingKey === 'dashboards:' + overviewPreset ? '保存中…' : '另存为仪表盘' }}
          </button>
          <button
            v-if="writable"
            type="button"
            class="filter-pill-btn"
            :disabled="!overviewDashboard?.cards.length || !!creatingKey"
            @click="customizeOverview"
          >
            基于此自定义
          </button>
        </template>

        <div v-else class="toolbar-search">
          <svg class="search-icon" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <circle cx="7.2" cy="7.2" r="4.8" stroke="currentColor" stroke-width="1.4" />
            <path d="M10.9 10.9L13.8 13.8" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
          </svg>
          <input
            v-model="search"
            type="search"
            aria-label="按名称搜索"
            :placeholder="active === 'templates' ? '搜索内置模板…' : active === 'dashboards' ? '搜索仪表盘名称…' : '搜索报表名称…'"
            @keydown.enter.prevent="searchNow"
          />
        </div>
      </div>
    </div>

    <p v-if="error" class="panel-error" role="alert">
      {{ error }}
      <button
        v-if="active !== 'overview'"
        type="button"
        class="text-button"
        @click="load(Boolean(active !== 'templates' && rows.length && cursor))"
      >
        重试
      </button>
    </p>

    <AnalyticsOverviewView
      v-if="active === 'overview'"
      :scope="scope"
      :template-key="overviewPreset"
      :permission-revision="permissionRevision"
      :refresh-nonce="overviewRefreshNonce"
      @loaded="overviewDashboard = $event"
      @permission-error="emit('permission-error')"
    />

    <template v-else-if="active === 'templates'">
      <p v-if="busy" class="empty" role="status">正在读取模板…</p>
      <template v-else-if="templates">
        <div class="tpl-section">
          <h3 class="tpl-heading">内置仪表盘模板（{{ filteredDashboards.length }}）</h3>
          <p v-if="!filteredDashboards.length" class="empty">没有匹配的仪表盘模板</p>
          <div v-else class="tpl-grid">
            <article v-for="tpl in filteredDashboards" :key="tpl.templateKey" class="tpl-card">
              <div class="tpl-card-head">
                <span class="cat-pill">{{ tpl.category }}</span>
                <span class="meta-pill">{{ tpl.cards.length }} 张卡片</span>
              </div>
              <h4 class="tpl-title">{{ tpl.name }}</h4>
              <p class="tpl-desc">{{ tpl.description }}</p>
              <div class="tpl-actions">
                <button
                  type="button"
                  class="secondary-button tpl-btn"
                  @click="emit('open-template', 'dashboards', tpl.templateKey)"
                >
                  查看
                </button>
                <button
                  v-if="writable"
                  type="button"
                  class="primary-button tpl-btn"
                  :disabled="!!creatingKey"
                  @click="quickCreateFromTemplate('dashboards', tpl.templateKey)"
                >
                  {{ creatingKey === 'dashboards:' + tpl.templateKey ? '创建中…' : '从模板新建' }}
                </button>
                <button
                  v-if="writable"
                  type="button"
                  class="text-button tpl-btn"
                  :disabled="!!creatingKey"
                  @click="customizeDashboardTemplate(tpl)"
                >
                  自定义
                </button>
              </div>
            </article>
          </div>
        </div>

        <div class="tpl-section">
          <h3 class="tpl-heading">内置报表模板（{{ filteredReports.length }}）</h3>
          <p v-if="!filteredReports.length" class="empty">没有匹配的报表模板</p>
          <div v-else class="tpl-grid">
            <article v-for="tpl in filteredReports" :key="tpl.templateKey" class="tpl-card">
              <div class="tpl-card-head">
                <span class="cat-pill">{{ tpl.category }}</span>
                <span class="meta-pill">{{ label(tpl.metric) }} · {{ label(tpl.presentation) }}</span>
              </div>
              <h4 class="tpl-title">{{ tpl.name }}</h4>
              <p class="tpl-desc">{{ tpl.description }}</p>
              <div class="tpl-actions">
                <button
                  type="button"
                  class="secondary-button tpl-btn"
                  @click="emit('open-template', 'reports', tpl.templateKey)"
                >
                  查看
                </button>
                <button
                  v-if="writable"
                  type="button"
                  class="primary-button tpl-btn"
                  :disabled="!!creatingKey"
                  @click="quickCreateFromTemplate('reports', tpl.templateKey)"
                >
                  {{ creatingKey === 'reports:' + tpl.templateKey ? '创建中…' : '从模板新建' }}
                </button>
                <button
                  v-if="writable"
                  type="button"
                  class="text-button tpl-btn"
                  :disabled="!!creatingKey"
                  @click="customizeReportTemplate(tpl)"
                >
                  自定义
                </button>
              </div>
            </article>
          </div>
        </div>
      </template>
    </template>

    <template v-else>
      <p v-if="busy" class="empty" role="status">正在读取…</p>
      <div v-else-if="!error && !rows.length" class="empty-block">
        <p class="empty">
          {{ applied ? '当前筛选范围内没有匹配的定义。' : active === 'reports' ? '当前范围内还没有已保存报表。' : '当前范围内还没有已保存仪表盘。' }}
        </p>
        <div v-if="!applied" class="empty-actions">
          <button type="button" class="secondary-button tpl-btn" @click="select('overview')">
            查看默认仪表盘
          </button>
          <button type="button" class="secondary-button tpl-btn" @click="select('templates')">
            浏览内置模板
          </button>
        </div>
      </div>

      <div v-if="rows.length" class="table-wrap" :class="{ 'is-compact': compact }">
        <table class="analytics-table">
          <thead>
            <tr>
              <th class="col-name">{{ active === 'dashboards' ? '仪表盘名称' : '报表名称' }}</th>
              <th>类型</th>
              <th>版本</th>
              <th>最近更新</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in rows" :key="row.id" class="def-row">
              <td class="cell-name">
                <a
                  class="title-link"
                  :href="row.webUrl"
                  @click.exact.prevent="emit('navigate', active, row.id)"
                >
                  {{ row.name }}
                </a>
              </td>
              <td data-label="类型">
                <span class="kind-pill" :class="active === 'dashboards' ? 'kind-dash' : 'kind-report'">
                  {{ active === 'dashboards' ? '仪表盘' : '报表' }}
                </span>
              </td>
              <td data-label="版本">
                <span class="ver-pill">v{{ row.version }}</span>
              </td>
              <td data-label="最近更新">
                <span class="date-text muted">{{ timeText(row.updatedAt) }}</span>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <button v-if="cursor" type="button" class="secondary-button more" :disabled="busy" @click="load(true)">
        加载更多
      </button>
    </template>
  </section>
</template>

<style scoped>
.catalog {
  display: grid;
  align-content: start;
  gap: 12px;
  min-width: 0;
}

.catalog-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 10px;
}

.toolbar-left,
.toolbar-right {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.toolbar-right {
  margin-left: auto;
}

.create-btn {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12.5px);
  font-weight: 600;
  white-space: nowrap;
}

.switch {
  display: inline-flex;
  align-items: center;
  height: var(--ctrl-h, 30px);
  padding: 2px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--canvas);
}

.seg-btn {
  display: inline-flex;
  align-items: center;
  height: calc(var(--ctrl-h, 30px) - 6px);
  min-height: 24px;
  padding: 0 11px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.seg-btn:hover {
  color: var(--ink);
}

.seg-btn[aria-pressed='true'] {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: 0 1px 2px rgba(16, 24, 40, 0.08);
}

.filter-select {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 26px 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background-color: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
}

.filter-select.active {
  border-color: #b6d3cf;
  background-color: var(--accent-soft);
  background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='12' height='12' viewBox='0 0 12 12' fill='none'%3E%3Cpath d='M3 4.5L6 7.5L9 4.5' stroke='%230b6b5f' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'/%3E%3C/svg%3E");
  color: var(--accent);
}

.filter-pill-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.filter-pill-btn:hover:not(:disabled) {
  border-color: var(--line-strong);
  background: var(--canvas);
}

.toolbar-search {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--muted);
  width: 196px;
}

.toolbar-search:focus-within {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px rgba(11, 107, 95, 0.14);
}

.search-icon {
  width: 13px;
  height: 13px;
  flex: none;
}

.toolbar-search input {
  width: 100%;
  min-width: 0;
  height: 100%;
  min-height: 0;
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--ink);
  font-size: var(--ctrl-font, 12px);
}

.toolbar-search input:focus-visible {
  outline: none;
}

.table-wrap {
  width: 100%;
  overflow-x: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.analytics-table {
  width: 100%;
  border-collapse: collapse;
  text-align: left;
  font-size: 13px;
}

.analytics-table thead th {
  padding: 9px 12px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.analytics-table tbody td {
  padding: 11px 12px;
  border-bottom: 1px solid var(--line-soft);
  vertical-align: middle;
}

.analytics-table tbody tr:last-child td {
  border-bottom: 0;
}

.def-row:hover {
  background: #fafcfb;
}

.col-name,
.cell-name {
  min-width: 260px;
}

.title-link {
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 600;
  text-decoration: none;
  overflow-wrap: anywhere;
}

.title-link:hover {
  color: var(--accent);
}

.kind-pill {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 6px;
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.kind-dash {
  background: var(--accent-soft);
  color: var(--accent);
}

.kind-report {
  background: #eef4ff;
  color: #2f5fb3;
}

.ver-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--muted);
  font-size: 11px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.date-text {
  color: var(--ink-2);
  font-size: 12.5px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.date-text.muted {
  color: var(--muted);
}

.panel-error {
  margin: 0;
  padding: 8px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.empty {
  margin: 0;
  padding: 18px 4px;
  color: var(--muted);
  font-size: 13px;
}

.empty-block {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 10px 14px;
  padding: 16px 18px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.empty-block .empty {
  padding: 0;
}

.empty-actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.tpl-section {
  display: grid;
  gap: 10px;
}

.tpl-heading {
  margin: 4px 0 0;
  font-size: 13.5px;
  font-weight: 650;
  color: var(--ink);
}

.tpl-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(min(100%, 290px), 1fr));
  gap: 12px;
}

.tpl-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 14px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.tpl-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  flex-wrap: wrap;
}

.cat-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.meta-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--muted);
  font-size: 11px;
  font-weight: 550;
}

.tpl-title {
  margin: 0;
  font-size: 14px;
  font-weight: 650;
  color: var(--ink);
}

.tpl-desc {
  margin: 0;
  font-size: 12.5px;
  line-height: 1.5;
  color: var(--muted);
  flex: 1;
}

.tpl-actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  padding-top: 4px;
}

.tpl-btn {
  min-height: var(--ctrl-h, 30px);
  padding: 0 11px;
  font-size: var(--ctrl-font, 12px);
}

.more {
  justify-self: center;
}

.catalog.is-compact .toolbar-right {
  margin-left: 0;
  width: 100%;
}

.catalog.is-compact .toolbar-search {
  flex: 1 1 180px;
  width: auto;
  min-height: var(--tap-min, 44px);
}

.catalog.is-compact .toolbar-search input {
  font-size: var(--mobile-font-body, 16px);
  min-height: 36px;
}

.catalog.is-compact .switch {
  height: auto;
}

.catalog.is-compact .create-btn,
.catalog.is-compact .filter-select,
.catalog.is-compact .filter-pill-btn,
.catalog.is-compact .seg-btn,
.catalog.is-compact .tpl-btn {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: 14px;
}

.catalog.is-compact .filter-select {
  font-size: var(--mobile-font-body, 16px);
}

.table-wrap.is-compact {
  border: 0;
  border-radius: 0;
  background: transparent;
  overflow: visible;
}

.table-wrap.is-compact .analytics-table,
.table-wrap.is-compact .analytics-table tbody {
  display: grid;
  gap: 10px;
}

.table-wrap.is-compact .analytics-table thead {
  display: none;
}

.table-wrap.is-compact .def-row {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px 10px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.table-wrap.is-compact .analytics-table tbody td {
  padding: 0;
  border: 0;
  min-width: 0;
}

.table-wrap.is-compact .cell-name {
  grid-column: 1 / -1;
  min-width: 0;
}

.table-wrap.is-compact td[data-label] {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.table-wrap.is-compact td[data-label]::before {
  content: attr(data-label);
  color: var(--muted);
  font-size: 11px;
}

@media (max-width: 760px) {
  .table-wrap {
    border: 0;
    background: transparent;
    overflow: visible;
  }

  .analytics-table thead {
    display: none;
  }

  .analytics-table,
  .analytics-table tbody {
    display: grid;
    gap: 10px;
  }

  .def-row {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 8px 10px;
    padding: 12px;
    border: 1px solid var(--line);
    border-radius: 10px;
    background: var(--surface);
  }

  .analytics-table tbody td {
    padding: 0;
    border: 0;
    min-width: 0;
  }

  .cell-name {
    grid-column: 1 / -1;
    min-width: 0;
  }
}
</style>
