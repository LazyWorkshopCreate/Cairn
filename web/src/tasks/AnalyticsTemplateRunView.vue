<script setup lang="ts">
import { randomUuid } from '../shared/uuid'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import AnalyticsChart from './AnalyticsChart.vue'
import DashboardView from './DashboardView.vue'
import DrilldownDrawer from './DrilldownDrawer.vue'
import {
  createFromTemplate,
  errorText,
  runDashboardTemplate,
  runReportTemplate,
  statusOf,
  type Card,
  type DashboardRun,
  type DefinitionKind,
  type DrillTarget,
  type Run,
  type Spec,
} from './analyticsApi'

const props = defineProps<{
  scope: string
  kind: DefinitionKind
  templateKey: string
  writable: boolean
  permissionRevision?: number
}>()

const emit = defineEmits<{
  back: []
  created: [kind: DefinitionKind, id: string]
  customize: [kind: DefinitionKind, seed: { name: string; spec?: Spec; cards?: Card[] }]
  'permission-error': []
}>()

const compact = computed(() => layoutState.level === 'compact')
const isReport = computed(() => props.kind === 'reports')
const noun = computed(() => (isReport.value ? '报表' : '仪表盘'))
const report = ref<Run>()
const dashboard = ref<DashboardRun>()
const cards = ref<Card[]>([])
const target = ref<DrillTarget>()
const busy = ref(false)
const saving = ref(false)
const error = ref('')
const saveError = ref('')
let generation = 0
let createRequestId = ''

const title = computed(() => (isReport.value ? report.value?.name : dashboard.value?.name) ?? `内置${noun.value}`)
const category = computed(() => (isReport.value ? report.value?.category : dashboard.value?.category) ?? '')
const description = computed(() => (isReport.value ? report.value?.description : dashboard.value?.description) ?? '')

async function load() {
  const seq = ++generation
  busy.value = true
  error.value = ''
  target.value = undefined
  try {
    if (isReport.value) {
      const data = await runReportTemplate(props.scope, props.templateKey)
      if (seq !== generation) return
      report.value = data
      dashboard.value = undefined
    } else {
      const data = await runDashboardTemplate(props.scope, props.templateKey)
      if (seq !== generation) return
      dashboard.value = data
      report.value = undefined
    }
  } catch (err) {
    if (seq !== generation) return
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
  } finally {
    if (seq === generation) busy.value = false
  }
}

async function quickSave() {
  if (!props.writable || saving.value) return
  saving.value = true
  saveError.value = ''
  if (!createRequestId) createRequestId = randomUuid()
  try {
    const receipt = await createFromTemplate(props.scope, props.kind, props.templateKey, createRequestId)
    const id = receipt.reportId ?? receipt.dashboardId
    createRequestId = ''
    if (id) emit('created', props.kind, id)
  } catch (err) {
    saveError.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
  } finally {
    saving.value = false
  }
}

function customize() {
  if (isReport.value && report.value?.spec) {
    emit('customize', 'reports', {
      name: report.value.name ?? '',
      spec: JSON.parse(JSON.stringify(report.value.spec)),
    })
  } else if (!isReport.value && dashboard.value) {
    emit('customize', 'dashboards', {
      name: dashboard.value.name ?? '',
      cards: dashboard.value.cards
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
}

async function rerunDrill() {
  const prev = target.value
  await load()
  if (!prev) return
  const activeRun = isReport.value
    ? report.value
    : dashboard.value?.cards.find(c => c.reportTemplateKey === prev.run.templateKey)?.result
  if (!activeRun) return
  const keys = Object.entries(prev.group.groupKey)
  const nextGroup = keys.length
    ? activeRun.groups.find(
        g => Object.keys(g.groupKey).length === keys.length && keys.every(([k, v]) => g.groupKey[k] === v),
      )
    : activeRun.totals
  if (nextGroup) target.value = { run: activeRun, group: nextGroup }
}

onMounted(load)
watch(() => [props.scope, props.kind, props.templateKey, props.permissionRevision], () => {
  createRequestId = ''
  void load()
})
onBeforeUnmount(() => {
  generation++
})
</script>

<template>
  <section class="tpl-view" :class="{ 'is-compact': compact }">
    <header class="heading">
      <div class="heading-left">
        <button type="button" class="secondary-button back-btn" @click="emit('back')">返回内置模板</button>
        <h2>{{ title }}</h2>
        <span class="tpl-pill">内置{{ noun }}</span>
        <span v-if="category" class="cat-pill">{{ category }}</span>
      </div>

      <div class="actions">
        <button type="button" class="secondary-button tool-btn" :disabled="busy" @click="load">刷新</button>
        <button
          v-if="writable"
          type="button"
          class="secondary-button tool-btn"
          :disabled="busy || saving || (isReport ? !report?.spec : !dashboard?.cards.length)"
          @click="customize"
        >
          基于模板自定义
        </button>
        <button
          v-if="writable"
          type="button"
          class="primary-button tool-btn"
          :disabled="busy || saving"
          @click="quickSave"
        >
          {{ saving ? '创建中…' : `从模板新建${noun}` }}
        </button>
      </div>
    </header>

    <p v-if="description" class="tpl-desc">{{ description }}</p>
    <p v-if="busy" class="status-note" role="status">正在运行内置{{ noun }}…</p>
    <p v-if="error" class="alert-box" role="alert">
      {{ error }}
      <button type="button" class="text-button" :disabled="busy" @click="load">重试</button>
    </p>
    <p v-if="saveError" class="alert-box" role="alert">{{ saveError }}</p>

    <AnalyticsChart
      v-if="isReport && report"
      :run="report"
      @drill="target = { run: report, group: $event }"
    />
    <DashboardView
      v-if="!isReport && dashboard"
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
      @permission-error="emit('permission-error')"
    />
  </section>
</template>

<style scoped>
.tpl-view {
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
.actions {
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
}

.tpl-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.cat-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--muted);
  font-size: 11px;
  font-weight: 600;
}

.tpl-desc {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}

.back-btn,
.tool-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: var(--ctrl-font, 12px);
}

.status-note {
  margin: 0;
  color: var(--muted);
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

.tpl-view.is-compact .back-btn,
.tpl-view.is-compact .tool-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
