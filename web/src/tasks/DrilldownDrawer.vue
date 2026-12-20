<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { layoutState } from '../mobile/layout'
import { isTaskId, isTaskReturnPath, withoutTaskOverlay } from '../taskRoutes'
import {
  drill,
  errorText,
  groupLabel,
  label,
  statusOf,
  timeText,
  type DrillTarget,
  type Fact,
  type RatioPart,
} from './analyticsApi'

const props = defineProps<{ scope: string; target: DrillTarget }>()
const emit = defineEmits<{ close: []; rerun: []; 'permission-error': [] }>()

const route = useRoute()
const compact = computed(() => layoutState.level === 'compact')
const part = ref<RatioPart>('denominator')
const rows = ref<Fact[]>([])
const cursor = ref('')
const asOf = ref('')
const busy = ref(false)
const error = ref('')
const stale = ref(false)
const heading = ref<HTMLElement | null>(null)
let generation = 0
const origin = document.activeElement

async function load(more = false) {
  const token = ++generation
  busy.value = true
  error.value = ''
  stale.value = false
  if (!more) {
    rows.value = []
    cursor.value = ''
    asOf.value = ''
  }
  try {
    const ratio = props.target.run.metric === 'deploymentSuccessRate'
    const page = await drill(
      props.scope,
      props.target,
      ratio ? part.value : undefined,
      more ? cursor.value : undefined,
    )
    if (token !== generation) return
    rows.value = more ? rows.value.concat(page.items) : page.items
    cursor.value = page.nextCursor ?? ''
    asOf.value = page.asOf
  } catch (err) {
    if (token !== generation) return
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) {
      rows.value = []
      cursor.value = ''
      emit('permission-error')
    }
    if (statusOf(err) === 409) {
      stale.value = true
      rows.value = []
      cursor.value = ''
    }
  } finally {
    if (token === generation) busy.value = false
  }
}

watch(
  () => [props.scope, props.target] as const,
  () => {
    part.value = 'denominator'
    void load()
    void nextTick(() => heading.value?.focus())
  },
  { immediate: true },
)

function destination(row: Fact) {
  let url: URL
  try {
    url = new URL(row.webUrl, 'https://workbench.invalid')
  } catch {
    return undefined
  }
  if (!['https:', 'http:'].includes(url.protocol) || !isTaskReturnPath(url.pathname)) return undefined
  const projectId = row.projectId ?? url.pathname.split('/')[2]
  if (!isTaskId(projectId) || !route?.path) return url.pathname + url.search
  const query = withoutTaskOverlay(route.query)
  if (isTaskId(row.taskId)) return { path: route.path, query: { ...query, task: row.taskId, taskProject: projectId } }
  if (isTaskId(row.releaseId)) {
    return {
      path: route.path,
      query: { ...query, release: row.releaseId, releaseProject: projectId, result: row.resultId },
    }
  }
  return url.pathname + url.search
}

const visibleRows = computed(() =>
  rows.value.map(fact => ({
    fact,
    to: destination(fact),
    label: fact.title ?? [fact.component, fact.version].filter(Boolean).join(' · '),
  })),
)

function setPart(next: RatioPart) {
  if (part.value !== next) {
    part.value = next
    void load()
  }
}

onBeforeUnmount(() => {
  generation++
  if (origin instanceof HTMLElement && origin.isConnected) origin.focus()
})
</script>

<template>
  <aside
    class="drill"
    :class="{ 'is-compact': compact }"
    aria-label="统计明细"
    @keydown.esc.stop="emit('close')"
  >
    <header class="drill-head">
      <div class="drill-title-block">
        <h3 ref="heading" tabindex="-1">统计明细</h3>
        <p class="drill-subtitle">
          {{ label(target.run.metric) }} ·
          {{ Object.keys(target.group.groupKey).length ? groupLabel(target.run, target.group) : '合计' }}
        </p>
      </div>
      <button type="button" class="secondary-button close-btn" @click="emit('close')">关闭</button>
    </header>

    <div class="drill-meta-bar">
      <p v-if="asOf" class="stamp">明细截至 {{ timeText(asOf) }} · 上海时间</p>
      <button v-if="!stale" type="button" class="text-button refresh-btn" :disabled="busy" @click="load()">
        刷新明细
      </button>
    </div>

    <div v-if="target.run.metric === 'deploymentSuccessRate'" class="parts" role="group" aria-label="部署口径">
      <button type="button" class="part-btn" :aria-pressed="part === 'denominator'" @click="setPart('denominator')">
        全部部署（分母）
      </button>
      <button type="button" class="part-btn" :aria-pressed="part === 'numerator'" @click="setPart('numerator')">
        成功部署（分子）
      </button>
    </div>

    <p v-if="error" class="drill-alert" role="alert">
      {{ error }}
      <button v-if="stale" type="button" class="secondary-button rerun-btn" @click="emit('rerun')">
        重新运行报表
      </button>
    </p>
    <p v-if="busy" class="drill-status" role="status">正在读取明细…</p>
    <p v-else-if="!error && !rows.length" class="drill-status">此口径下暂无明细</p>

    <ul v-if="visibleRows.length" class="drill-list">
      <li
        v-for="row in visibleRows"
        :key="row.fact.eventVersion != null ? `${row.fact.taskId}-${row.fact.eventVersion}` : (row.fact.taskId ?? row.fact.resultId ?? row.fact.releaseId)"
        class="drill-row"
      >
        <div class="drill-row-head">
          <RouterLink v-if="row.to" class="drill-link" :to="row.to">{{ row.label }}</RouterLink>
          <span v-else class="drill-plain">{{ row.label }}</span>
          <span
            v-if="row.fact.pointsDelta != null"
            class="delta-badge"
            :class="row.fact.pointsDelta > 0 ? 'delta-pos' : 'delta-neg'"
          >
            {{ row.fact.pointsDelta > 0 ? `+${row.fact.pointsDelta} 点` : `${row.fact.pointsDelta} 点（冲正）` }}
          </span>
        </div>
        <small class="drill-fact-meta">
          {{
            [
              row.fact.projectName,
              row.fact.actorDisplayName ? `记录人 ${row.fact.actorDisplayName}` : row.fact.assigneeDisplayName,
              row.fact.estimatedPoints != null || (row.fact.spentPoints ?? 0) > 0
                ? `工作量 ${row.fact.spentPoints ?? 0}${row.fact.estimatedPoints != null ? ' / ' + row.fact.estimatedPoints : ''} 点`
                : null,
              row.fact.recordedAt ? timeText(row.fact.recordedAt) : null,
              row.fact.environment,
              row.fact.action && label(row.fact.action),
              row.fact.outcome && label(row.fact.outcome),
              row.fact.status && label(row.fact.status),
              row.fact.noteSummary,
            ]
              .filter(Boolean)
              .join(' · ')
          }}
        </small>
      </li>
    </ul>

    <div v-if="cursor && !stale" class="drill-foot">
      <button type="button" class="secondary-button more-btn" :disabled="busy" @click="load(true)">更多明细</button>
    </div>
  </aside>
</template>

<style scoped>
.drill {
  position: fixed;
  inset: 0 0 0 auto;
  width: min(420px, 95vw);
  box-sizing: border-box;
  z-index: 120;
  display: flex;
  flex-direction: column;
  gap: 10px;
  overflow-y: auto;
  padding: calc(14px + var(--safe-top, 0px)) max(16px, var(--safe-right, 0px)) calc(18px + var(--safe-bottom, 0px)) 16px;
  background: var(--surface);
  color: var(--ink);
  border-left: 1px solid var(--line);
  box-shadow: -12px 0 32px rgba(16, 24, 40, 0.12);
}

.drill-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 10px;
  padding-bottom: 10px;
  border-bottom: 1px solid var(--line);
}

.drill-title-block {
  display: grid;
  gap: 3px;
  min-width: 0;
}

.drill h3 {
  margin: 0;
  font-size: 15px;
  font-weight: 700;
  color: var(--ink);
}

.drill-subtitle {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
  overflow-wrap: anywhere;
}

.close-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: 12px;
  flex: none;
}

.drill-meta-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
}

.stamp {
  margin: 0;
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
}

.refresh-btn {
  min-height: var(--ctrl-btn-icon, 26px);
  padding: 2px 6px;
  font-size: 12px;
}

.parts {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
  padding: 2px;
  border: 1px solid var(--line);
  border-radius: 7px;
  background: var(--canvas);
  align-self: flex-start;
}

.part-btn {
  min-height: var(--ctrl-btn-icon, 26px);
  padding: 0 10px;
  border: 0;
  border-radius: 5px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
}

.part-btn[aria-pressed='true'] {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: 0 1px 2px rgba(16, 24, 40, 0.08);
}

.drill-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
}

.drill-row {
  padding: 10px 0;
  border-bottom: 1px solid var(--line-soft);
  display: grid;
  gap: 3px;
  overflow-wrap: anywhere;
}

.drill-row:last-child {
  border-bottom: 0;
}

.drill-link {
  color: var(--accent);
  font-size: 13px;
  font-weight: 600;
  text-decoration: none;
}

.drill-link:hover {
  text-decoration: underline;
}

.drill-plain {
  color: var(--ink);
  font-size: 13px;
  font-weight: 600;
}

.drill-fact-meta {
  color: var(--muted);
  font-size: 12px;
}

.drill-row-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px;
}

.delta-badge {
  padding: 1px 6px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.delta-badge.delta-pos {
  background: #ecfdf3;
  color: #15803d;
}

.delta-badge.delta-neg {
  background: #fef2f2;
  color: var(--danger);
}

.drill-alert {
  margin: 0;
  padding: 8px 10px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
  display: grid;
  gap: 8px;
}

.rerun-btn {
  justify-self: start;
}

.drill-status {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}

.drill-foot {
  padding-top: 6px;
  display: flex;
  justify-content: center;
}

.more-btn {
  width: 100%;
}

.drill.is-compact {
  width: 100vw;
  border-left: 0;
}

.drill.is-compact .close-btn,
.drill.is-compact .refresh-btn,
.drill.is-compact .part-btn,
.drill.is-compact .more-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
