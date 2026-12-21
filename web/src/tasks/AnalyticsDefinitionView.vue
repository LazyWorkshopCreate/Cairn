<script setup lang="ts">
import { randomUuid } from '../shared/uuid'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ApiError } from '../api'
import { layoutState } from '../mobile/layout'
import AnalyticsChart from './AnalyticsChart.vue'
import DashboardView from './DashboardView.vue'
import DrilldownDrawer from './DrilldownDrawer.vue'
import ReportSpecEditor from './ReportSpecEditor.vue'
import { shareableTaskUrl } from './tasksApi'
import {
  errorText,
  getCatalog,
  getDefinition,
  preview,
  remove,
  runDashboard,
  runReport,
  save,
  statusOf,
  type Card,
  type Catalog,
  type DashboardRun,
  type DefinitionKind,
  type DrillTarget,
  type OpenDefinition,
  type Run,
  type Spec,
} from './analyticsApi'

const props = defineProps<{
  scope: string
  kind: DefinitionKind
  id?: string
  writable: boolean
  permissionRevision?: number
  initialDraft?: { name: string; spec?: Spec; cards?: Card[] }
}>()
const emit = defineEmits<{ navigate: [kind?: DefinitionKind, id?: string]; 'permission-error': [] }>()

const compact = computed(() => layoutState.level === 'compact')
const isReport = computed(() => props.kind === 'reports')
const noun = computed(() => (isReport.value ? '报表' : '仪表盘'))
const opened = ref<OpenDefinition>()
const latest = ref<OpenDefinition>()
const catalog = ref<Catalog>()
const name = ref(props.initialDraft?.name ?? '')
const cards = ref<Card[]>(props.initialDraft?.cards ? JSON.parse(JSON.stringify(props.initialDraft.cards)) : [])
const spec = ref<Spec>(
  props.initialDraft?.spec
    ? JSON.parse(JSON.stringify(props.initialDraft.spec))
    : {
        schemaVersion: 1,
        source: 'tasksCurrent',
        metric: 'taskCount',
        presentation: 'number',
        groupBy: [],
        filters: [],
      },
)
const report = ref<Run>()
const dashboard = ref<DashboardRun>()
const target = ref<DrillTarget>()
const editing = ref(!props.id)
const confirming = ref(false)
const conflict = ref(false)
const denied = ref(false)
const busy = ref(false)
const error = ref('')
const notice = ref('')
const manualLink = ref('')
let generation = 0
let lastIntent = ''
let requestId = ''

function keyFor(intent: string) {
  if (lastIntent !== intent) {
    lastIntent = intent
    requestId = randomUuid()
  }
  return requestId
}

function handle(err: unknown) {
  error.value = errorText(err)
  if (statusOf(err) === 412) conflict.value = true
  if ([403, 404].includes(statusOf(err) ?? 0)) {
    denied.value = true
    target.value = undefined
    report.value = undefined
    dashboard.value = undefined
    opened.value = undefined
    latest.value = undefined
    cards.value = []
    name.value = ''
    manualLink.value = ''
    emit('permission-error')
  }
}

function handlePermission() {
  handle(new ApiError(403, '当前账号无权访问'))
}

async function perform(fn: (seq: number) => Promise<void>) {
  if (busy.value) return
  const seq = ++generation
  busy.value = true
  error.value = ''
  notice.value = ''
  try {
    await fn(seq)
  } catch (err) {
    if (seq === generation) handle(err)
  } finally {
    if (seq === generation) busy.value = false
  }
}

function startEdit() {
  if (opened.value) {
    const base = opened.value.body
    name.value = base.name
    if (base.spec) spec.value = JSON.parse(JSON.stringify(base.spec))
    cards.value = (base.cards ?? []).map(c => ({ cardId: c.cardId, title: c.title, reportId: c.reportId }))
  }
  editing.value = true
  report.value = undefined
  target.value = undefined
  error.value = ''
  confirming.value = false
  conflict.value = false
  latest.value = undefined
}

async function fetchRun(seq: number) {
  if (!props.id) return
  if (isReport.value) {
    const data = await runReport(props.scope, props.id)
    if (seq === generation) report.value = data
  } else {
    const data = await runDashboard(props.scope, props.id)
    if (seq === generation) dashboard.value = data
  }
}

function refresh() {
  target.value = undefined
  return perform(async seq => {
    report.value = undefined
    dashboard.value = undefined
    if (!opened.value && props.id) {
      const info = await getDefinition(props.scope, props.kind, props.id)
      if (seq !== generation) return
      opened.value = info
    }
    await fetchRun(seq)
  })
}

async function initialize() {
  await perform(async seq => {
    if (isReport.value) {
      const data = await getCatalog(props.scope)
      if (seq !== generation) return
      catalog.value = data
    }
    if (props.id) {
      const data = await getDefinition(props.scope, props.kind, props.id)
      if (seq !== generation) return
      opened.value = data
      await fetchRun(seq)
    }
  })
}

function previewDraft() {
  target.value = undefined
  report.value = undefined
  const snapshot = JSON.stringify(spec.value)
  return perform(async seq => {
    const data = await preview(props.scope, spec.value)
    if (seq === generation && snapshot === JSON.stringify(spec.value)) report.value = data
  })
}

function submit() {
  if (!props.writable || conflict.value || !name.value.trim()) return
  const body = isReport.value
    ? { name: name.value.trim(), spec: spec.value }
    : { name: name.value.trim(), cards: cards.value.map(c => ({ ...c, title: c.title?.trim() || null })) }
  return perform(async seq => {
    const result = await save(props.scope, props.kind, body, keyFor('save' + JSON.stringify(body)), opened.value)
    if (seq !== generation) return
    if (!props.id) {
      emit('navigate', props.kind, result.reportId ?? result.dashboardId)
      return
    }
    editing.value = false
    report.value = undefined
    dashboard.value = undefined
    target.value = undefined
    const data = await getDefinition(props.scope, props.kind, props.id)
    if (seq !== generation) return
    opened.value = data
    await fetchRun(seq)
  })
}

function deleteDefinition() {
  if (!opened.value || !props.writable || conflict.value) return
  const original = opened.value
  return perform(async seq => {
    await remove(props.scope, props.kind, original, keyFor('delete' + original.body.id))
    if (seq === generation) emit('navigate', props.kind)
  })
}

function compare() {
  return perform(async seq => {
    const data = await getDefinition(props.scope, props.kind, props.id!)
    if (seq === generation) latest.value = data
  })
}

function acceptVersion() {
  if (latest.value) {
    opened.value = latest.value
    latest.value = undefined
    conflict.value = false
    notice.value = '已采用核对后的版本。请确认草稿并重新提交。'
  }
}

function cancel() {
  if (!props.id) {
    emit('navigate', props.kind)
    return
  }
  editing.value = false
  conflict.value = false
  latest.value = undefined
  confirming.value = false
  opened.value = undefined
  void refresh()
}

async function copyLink() {
  if (!opened.value) return
  const seq = generation
  try {
    const url = await shareableTaskUrl(opened.value.link)
    if (seq !== generation) return
    try {
      await navigator.clipboard.writeText(url)
      if (seq === generation) notice.value = '链接已复制'
    } catch {
      if (seq === generation) {
        manualLink.value = url
        notice.value = '请选择并复制链接'
      }
    }
  } catch (err) {
    if (seq === generation) handle(err)
  }
}

function rerunDrill() {
  const previous = target.value
  if (!previous) return
  return perform(async seq => {
    target.value = undefined
    if (editing.value || !props.id) {
      const data = await preview(props.scope, spec.value)
      if (seq !== generation) return
      report.value = data
    } else {
      report.value = undefined
      dashboard.value = undefined
      await fetchRun(seq)
    }
    if (seq !== generation) return
    const run = isReport.value
      ? report.value
      : dashboard.value?.cards.find(c => c.result.reportId === previous.run.reportId)?.result
    if (!run) return
    const keys = Object.entries(previous.group.groupKey)
    const group = keys.length
      ? run.groups.find(
          g => Object.keys(g.groupKey).length === keys.length && keys.every(([k, v]) => g.groupKey[k] === v),
        )
      : run.totals
    if (group) target.value = { run, group }
    else notice.value = '报表已刷新，原分组不在当前结果中。'
  })
}

onMounted(initialize)

watch(() => props.permissionRevision, () => {
  generation++
  busy.value = false
  target.value = undefined
  report.value = undefined
  dashboard.value = undefined
  confirming.value = false
  if (!props.writable && editing.value) notice.value = '项目权限已变更，当前为只读。'
  if (isReport.value && !catalog.value) void initialize()
  else if (props.id && !editing.value) void refresh()
})

watch(
  spec,
  () => {
    if (editing.value) {
      report.value = undefined
      target.value = undefined
    }
  },
  { deep: true },
)

onBeforeUnmount(() => {
  generation++
})
</script>

<template>
  <section class="def-view" :class="{ 'is-compact': compact }">
    <header class="heading">
      <div class="heading-left">
        <button type="button" class="secondary-button back-btn" @click="emit('navigate', kind)">
          返回统计目录
        </button>
        <h2>{{ editing ? (id ? '编辑' : writable ? '新建' : '预览') + noun : (opened?.body.name ?? noun) }}</h2>
        <span v-if="opened && !editing" class="ver-pill">v{{ opened.body.version }}</span>
      </div>

      <div v-if="opened && !editing && !denied && !confirming" class="actions">
        <button type="button" class="secondary-button tool-btn" :disabled="busy" @click="refresh">刷新</button>
        <button type="button" class="secondary-button tool-btn" @click="copyLink">复制链接</button>
        <button v-if="writable" type="button" class="secondary-button tool-btn" :disabled="busy" @click="startEdit">
          编辑
        </button>
        <button v-if="writable" type="button" class="secondary-button danger-btn tool-btn" :disabled="busy" @click="confirming = true">
          删除
        </button>
      </div>
    </header>

    <p v-if="busy" class="status-note" role="status">正在处理…</p>
    <p v-if="error" class="alert-box" role="alert">
      {{ error }}
      <button v-if="!conflict && !editing && !denied && !confirming" type="button" class="text-button" :disabled="busy" @click="initialize">
        重试
      </button>
      <button v-if="!catalog && isReport && editing && !denied" type="button" class="text-button" :disabled="busy" @click="initialize">
        重新读取指标
      </button>
    </p>
    <p v-if="notice" class="notice-box" role="status">{{ notice }}</p>
    <input
      v-if="manualLink"
      aria-label="页面链接"
      readonly
      :value="manualLink"
      @focus="($event.target as HTMLInputElement).select()"
    />

    <template v-if="!denied">
      <div v-if="conflict" class="conflict">
        <button type="button" class="secondary-button" :disabled="busy" @click="compare">读取最新定义</button>
        <template v-if="latest">
          <p>当前版本 v{{ latest.body.version }} · {{ latest.body.name }}</p>
          <details open>
            <summary>当前保存的{{ noun }}定义</summary>
            <pre>{{ JSON.stringify(latest.body.spec ?? latest.body.cards, null, 2) }}</pre>
          </details>
          <button type="button" class="primary-button" @click="acceptVersion">我已核对，采用此版本</button>
        </template>
      </div>

      <div v-if="confirming && opened" class="confirm">
        <p>删除「{{ opened.body.name }}」？</p>
        <button type="button" class="danger-button" :disabled="busy || conflict" @click="deleteDefinition">确认删除</button>
        <button type="button" class="secondary-button" @click="cancel">取消</button>
      </div>

      <form v-if="editing" class="editor" @submit.prevent="submit">
        <label v-if="writable || name" class="name">
          名称
          <input v-model="name" :readonly="!writable" required maxlength="120" />
        </label>
        <ReportSpecEditor
          v-if="isReport && catalog"
          v-model="spec"
          :catalog="catalog"
          :scope="scope"
          :permission-revision="permissionRevision"
        />
        <DashboardView
          v-if="!isReport"
          v-model="cards"
          editing
          :scope="scope"
          :permission-revision="permissionRevision"
          :result="dashboard"
          @permission-error="handlePermission"
        />
        <div class="actions">
          <button v-if="isReport" type="button" class="secondary-button" :disabled="!catalog || busy" @click="previewDraft">
            预览数据
          </button>
          <button
            v-if="writable"
            type="submit"
            class="primary-button"
            :disabled="busy || conflict || !name.trim() || (isReport ? !catalog : !cards.length)"
          >
            保存{{ noun }}
          </button>
          <button type="button" class="secondary-button" :disabled="busy" @click="cancel">取消</button>
        </div>
      </form>

      <AnalyticsChart
        v-if="isReport && report"
        :run="report"
        @drill="target = { run: report, group: $event }"
      />
      <DashboardView
        v-if="!isReport && !editing && dashboard"
        v-model="cards"
        :editing="false"
        :scope="scope"
        :result="dashboard"
        @drill="target = $event"
      />
      <DrilldownDrawer
        v-if="target"
        :scope="scope"
        :target="target"
        @close="target = undefined"
        @rerun="rerunDrill"
        @permission-error="handlePermission"
      />
    </template>
  </section>
</template>

<style scoped>
.def-view {
  display: grid;
  gap: 12px;
  min-width: 0;
}

.heading {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 12px;
  padding-bottom: 10px;
  border-bottom: 1px solid var(--line);
}

.heading-left,
.actions,
.confirm {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.heading h2 {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  color: var(--ink);
  overflow-wrap: anywhere;
}

.ver-pill {
  padding: 1px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 600;
}

.back-btn,
.tool-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: var(--ctrl-font, 12px);
}

.danger-btn {
  border-color: #f3c4c0;
  color: var(--danger);
}

.danger-btn:hover {
  background: #fef2f2;
}

.editor {
  display: grid;
  gap: 14px;
  max-width: 52rem;
  padding: 14px 16px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.name {
  display: grid;
  gap: 5px;
  margin: 0;
}

.name input {
  width: 100%;
  min-height: var(--ctrl-h, var(--control-height));
}

.conflict,
.confirm {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  display: grid;
  gap: 8px;
}

.confirm {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
}

.confirm p,
.conflict p {
  margin: 0;
}

.conflict pre {
  overflow: auto;
  max-height: 18rem;
  font-size: 12px;
  background: var(--surface);
  padding: 10px;
  border-radius: 6px;
  border: 1px solid var(--line);
}

.status-note {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}

.notice-box {
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12.5px;
}

.alert-box {
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.def-view.is-compact .back-btn,
.def-view.is-compact .tool-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
