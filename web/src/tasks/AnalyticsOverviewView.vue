<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import DashboardView from './DashboardView.vue'
import DrilldownDrawer from './DrilldownDrawer.vue'
import {
  errorText,
  formatted,
  label,
  runDashboardTemplate,
  statusOf,
  timeText,
  type Card,
  type DashboardRun,
  type DrillTarget,
} from './analyticsApi'

const props = defineProps<{
  scope: string
  templateKey: string
  permissionRevision?: number
  refreshNonce?: number
}>()

const emit = defineEmits<{
  'permission-error': []
  loaded: [dashboard: DashboardRun | undefined]
}>()

const compact = computed(() => layoutState.level === 'compact')
const dashboard = ref<DashboardRun>()
const cards = ref<Card[]>([])
const target = ref<DrillTarget>()
const busy = ref(false)
const error = ref('')
let generation = 0

async function load() {
  const seq = ++generation
  busy.value = true
  error.value = ''
  target.value = undefined
  try {
    const data = await runDashboardTemplate(props.scope, props.templateKey)
    if (seq !== generation) return
    dashboard.value = data
    emit('loaded', data)
  } catch (err) {
    if (seq !== generation) return
    dashboard.value = undefined
    emit('loaded', undefined)
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
  } finally {
    if (seq === generation) busy.value = false
  }
}

async function rerunDrill() {
  const prev = target.value
  await load()
  if (!prev) return
  const activeRun = dashboard.value?.cards.find(c => c.reportTemplateKey === prev.run.templateKey)?.result
  if (!activeRun) return
  const keys = Object.entries(prev.group.groupKey)
  const nextGroup = keys.length
    ? activeRun.groups.find(
        g => Object.keys(g.groupKey).length === keys.length && keys.every(([k, v]) => g.groupKey[k] === v),
      )
    : activeRun.totals
  if (nextGroup) target.value = { run: activeRun, group: nextGroup }
}

const kpis = computed(() =>
  (dashboard.value?.cards ?? []).map(card => {
    const run = card.result
    const isRatio = run.metric === 'deploymentSuccessRate'
    const numeric = run.totals.value
    const isAlert = run.metric === 'overdueTaskCount' && typeof numeric === 'number' && numeric > 0
    const sub = isRatio
      ? `成功 ${run.totals.numerator ?? 0} / 部署 ${run.totals.denominator ?? 0}`
      : run.resolvedRange
        ? `${run.resolvedRange.from} 至 ${run.resolvedRange.to}`
        : label(run.metric)
    return {
      cardId: card.cardId,
      title: card.title || card.reportName,
      metricLabel: label(run.metric),
      valueText: formatted(run.totals, isRatio),
      sub,
      isAlert,
      run,
    }
  }),
)

onMounted(load)
watch(
  () => [props.scope, props.templateKey, props.permissionRevision, props.refreshNonce],
  () => { void load() },
)
onBeforeUnmount(() => {
  generation++
})

defineExpose({ load, dashboard, busy })
</script>

<template>
  <section class="overview" :class="{ 'is-compact': compact }" aria-label="默认仪表盘">
    <p v-if="error" class="panel-error" role="alert">
      {{ error }}
      <button type="button" class="text-button" :disabled="busy" @click="load">重试</button>
    </p>
    <p v-if="busy && !dashboard" class="empty" role="status">正在加载默认仪表盘…</p>

    <template v-if="dashboard">
      <div class="overview-meta">
        <div class="overview-heading">
          <strong class="overview-title">{{ dashboard.name || '默认仪表盘' }}</strong>
          <span v-if="dashboard.category" class="cat-pill">{{ dashboard.category }}</span>
        </div>
        <span class="overview-stamp">更新于 {{ timeText(dashboard.asOf) }} · 上海时间</span>
      </div>

      <div v-if="kpis.length" class="overview-kpis" role="region" aria-label="核心指标汇总">
        <button
          v-for="item in kpis"
          :key="item.cardId"
          type="button"
          class="kpi-tile"
          :class="{ 'is-alert': item.isAlert }"
          @click="target = { run: item.run, group: item.run.totals }"
        >
          <span class="kpi-top">
            <span class="kpi-title">{{ item.title }}</span>
            <span class="kpi-tag">{{ item.metricLabel }}</span>
          </span>
          <strong class="kpi-value">{{ item.valueText }}</strong>
          <span class="kpi-sub">{{ item.sub }}</span>
        </button>
      </div>

      <DashboardView
        v-model="cards"
        :editing="false"
        :scope="scope"
        :result="dashboard"
        @drill="target = $event"
      />
    </template>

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
.overview {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 12px;
  min-width: 0;
}

.overview-meta {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px 12px;
}

.overview-heading {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.overview-title {
  font-size: 13.5px;
  font-weight: 650;
  color: var(--ink);
}

.cat-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 5px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.overview-stamp {
  color: var(--muted);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}

.overview-kpis {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 200px), 1fr));
  gap: 10px;
  border-bottom: 1px solid var(--line);
  padding-bottom: 12px;
}

.kpi-tile {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  padding: 10px;
  min-width: 0;
  border: 0;
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink);
  text-align: left;
  transition: border-color 0.14s ease, background-color 0.14s ease;
}

.kpi-tile:hover {
  background: var(--canvas);
}

.kpi-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  width: 100%;
}

.kpi-title {
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.kpi-tag {
  flex: none;
  padding: 1px 6px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 10.5px;
  font-weight: 550;
}

.kpi-value {
  font-size: 30px;
  line-height: 1.15;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
  color: var(--ink);
}

.kpi-tile.is-alert .kpi-value {
  color: var(--danger);
}

.kpi-sub {
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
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
  color: var(--muted);
  padding: 20px 4px;
  font-size: 13px;
}
</style>
