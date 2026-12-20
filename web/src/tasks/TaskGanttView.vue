<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import {
  avatarChar,
  avatarTone,
  dateAt,
  formatPoints,
  formatShortDate,
  formatWorkloadSummary,
  statusLabel,
  type GanttAssigneeGroup,
  type Row,
} from './tasksApi'

const props = withDefaults(
  defineProps<{
    rows: Row[]
    groups?: GanttAssigneeGroup[]
    groupBy?: 'task' | 'assignee'
    from: string
    to: string
    unit: 'week' | 'month'
    total: number
    assigneeCount?: number
    businessDate?: string
  }>(),
  {
    groups: () => [],
    groupBy: 'task',
    assigneeCount: undefined,
    businessDate: undefined,
  },
)

const emit = defineEmits<{
  open: [row: Row]
  range: [unit: 'week' | 'month', movement: 'today' | 'previous' | 'next' | 'switch']
  'update:groupBy': [mode: 'task' | 'assignee']
}>()

const compact = computed(() => layoutState.level === 'compact')
const collapsedIds = ref(new Set<string | null>())

watch(
  () => props.groups,
  nextGroups => {
    const valid = new Set(nextGroups.map(g => g.assigneeId))
    const pruned = new Set<string | null>()
    for (const id of collapsedIds.value) {
      if (valid.has(id)) pruned.add(id)
    }
    collapsedIds.value = pruned
  },
)

const ordinal = (s: string) => Date.parse(s + 'T00:00:00Z') / 86400000
const days = computed(() => Math.max(1, ordinal(props.to) - ordinal(props.from) + 1))

const ticks = computed(() => {
  const totalDays = days.value
  if (totalDays <= 10) return Array.from({ length: totalDays }, (_, i) => i)
  const step = totalDays <= 20 ? 3 : 5
  const indices: number[] = []
  for (let i = 0; i < totalDays; i += step) indices.push(i)
  if (indices[indices.length - 1] !== totalDays - 1) {
    if (totalDays - 1 - indices[indices.length - 1]! < 2) {
      indices[indices.length - 1] = totalDays - 1
    } else {
      indices.push(totalDays - 1)
    }
  }
  return indices
})

const todayOffset = computed(() => {
  if (!props.businessDate) return null
  const idx = ordinal(props.businessDate) - ordinal(props.from)
  if (idx < 0 || idx >= days.value) return null
  return idx
})

const todayPercent = computed(() =>
  todayOffset.value === null ? null : `${(100 * (todayOffset.value + 0.5)) / days.value}%`,
)

const todayLabel = computed(() =>
  props.businessDate ? `今日 ${Number(props.businessDate.slice(-2))}` : '今日',
)

function spanDates(startDate: string, endDate: string) {
  const fromOrd = ordinal(props.from)
  const start = Math.max(0, ordinal(startDate) - fromOrd)
  const end = Math.min(days.value - 1, Math.max(start, ordinal(endDate) - fromOrd))
  return {
    '--left': `${(100 * start) / days.value}%`,
    '--width': `${(100 * (end - start + 1)) / days.value}%`,
  }
}

function span(row: Row) {
  const start = row.plannedStartDate ?? row.dueDate
  const end = row.dueDate ?? row.plannedStartDate
  return start && end ? spanDates(start, end) : undefined
}

function pointLabel(row: Row, short = false): string {
  const date = row.dueDate ?? row.plannedStartDate
  return date ? `${row.dueDate ? '截止' : '开始'} ${short ? formatShortDate(date) : date}` : ''
}

function barTone(row: Row): string {
  if (row.isOverdue) return 'bar-overdue'
  return `bar-${row.statusCategory || row.status}`
}

function tickLabel(offset: number): string {
  const iso = dateAt(props.from, offset)
  return `${iso.slice(5, 7)}/${iso.slice(8, 10)}`
}

const isAssigneeMode = computed(() => props.groupBy === 'assignee')
const effectiveAssigneeCount = computed(() => props.assigneeCount ?? props.groups.length)
const isEmpty = computed(() => (isAssigneeMode.value ? props.groups.length === 0 : props.rows.length === 0))

const allCollapsed = computed(
  () => props.groups.length > 0 && props.groups.every(g => collapsedIds.value.has(g.assigneeId)),
)

function toggleGroup(assigneeId: string | null) {
  const next = new Set(collapsedIds.value)
  if (next.has(assigneeId)) next.delete(assigneeId)
  else next.add(assigneeId)
  collapsedIds.value = next
}

function toggleAllGroups() {
  if (allCollapsed.value) {
    collapsedIds.value = new Set()
  } else {
    collapsedIds.value = new Set(props.groups.map(g => g.assigneeId))
  }
}

function groupRiskParts(group: GanttAssigneeGroup): { text: string; tone: 'danger' | 'warn' | 'muted' }[] {
  const parts: { text: string; tone: 'danger' | 'warn' | 'muted' }[] = []
  if (group.overdueCount > 0) parts.push({ text: `${group.overdueCount} 项逾期`, tone: 'danger' })
  if (group.overlapDays > 0) parts.push({ text: `并行 ${group.overlapDays} 天`, tone: 'danger' })
  if (group.needsReassignmentCount > 0) {
    parts.push({ text: `${group.needsReassignmentCount} 项需改派`, tone: 'warn' })
  }
  if (!parts.length) {
    parts.push({
      text: `${formatShortDate(group.spanStart)}–${formatShortDate(group.spanEnd)}`,
      tone: 'muted',
    })
  }
  return parts
}
</script>

<template>
  <section class="gantt" :class="{ 'is-compact': compact }" aria-label="甘特图">
    <div class="calendar-actions">
      <div class="actions-left">
        <div class="segmented-group" role="group" aria-label="甘特图分组">
          <button
            type="button"
            class="seg-btn"
            :aria-pressed="!isAssigneeMode"
            @click="emit('update:groupBy', 'task')"
          >
            按任务
          </button>
          <button
            type="button"
            class="seg-btn"
            :aria-pressed="isAssigneeMode"
            @click="emit('update:groupBy', 'assignee')"
          >
            按人
          </button>
        </div>

        <div class="segmented-group mode" role="group" aria-label="时间跨度">
          <button
            v-for="u in (['week', 'month'] as const)"
            :key="u"
            type="button"
            class="seg-btn"
            :aria-pressed="unit === u"
            @click="emit('range', u, 'switch')"
          >
            {{ u === 'week' ? '周' : '月' }}
          </button>
        </div>

        <div class="nav-group">
          <button type="button" class="nav-btn" @click="emit('range', unit, 'previous')">
            ‹ 上一{{ unit === 'week' ? '周' : '月' }}
          </button>
          <button type="button" class="nav-btn today-btn" @click="emit('range', unit, 'today')">
            今天
          </button>
          <button type="button" class="nav-btn" @click="emit('range', unit, 'next')">
            下一{{ unit === 'week' ? '周' : '月' }} ›
          </button>
        </div>

        <b class="range-title">{{ from }} 至 {{ to }}</b>
      </div>

      <div class="actions-right">
        <div class="legend" aria-label="图例">
          <span class="legend-item">
            <span class="legend-dot dot-plan" aria-hidden="true" />
            计划区间
          </span>
          <span class="legend-item">
            <span class="legend-dot dot-overdue" aria-hidden="true" />
            已逾期
          </span>
          <span v-if="isAssigneeMode" class="legend-item">
            <span class="legend-dot dot-span" aria-hidden="true" />
            个人总占期
          </span>
          <span class="legend-item">
            <span class="legend-diamond" aria-hidden="true" />
            仅截止日
          </span>
        </div>

        <span class="gantt-total">
          <template v-if="isAssigneeMode">
            {{ effectiveAssigneeCount }} 人 · {{ total }} 项
          </template>
          <template v-else>
            共 {{ total }} 项
          </template>
        </span>
      </div>
    </div>

    <p v-if="isEmpty" class="gantt-empty">当前筛选范围内没有任务。</p>

    <div v-else class="scroll">
      <div class="timeline">
        <div class="entry header">
          <div class="header-left">
            <span>{{ isAssigneeMode ? '负责人 / 任务排期' : '任务名称 / 负责人' }}</span>
            <button
              v-if="isAssigneeMode && groups.length > 0"
              type="button"
              class="expand-toggle-btn"
              @click="toggleAllGroups"
            >
              {{ allCollapsed ? '全部展开' : '全部折叠' }}
            </button>
          </div>
          <div class="axis">
            <span
              v-for="i in ticks"
              :key="i"
              class="axis-tick"
              :class="{ 'is-first': i === 0, 'is-last': i === days - 1 }"
              :style="{
                left: i === 0 ? '6px' : i === days - 1 ? 'calc(100% - 6px)' : (100 * (i + 0.5)) / days + '%',
              }"
            >
              {{ tickLabel(i) }}
            </span>
            <span
              v-if="todayPercent"
              class="today-pill"
              :style="{ left: todayPercent }"
            >
              {{ todayLabel }}
            </span>
          </div>
        </div>

        <template v-if="!isAssigneeMode">
          <button
            v-for="r in rows"
            :key="r.taskId"
            type="button"
            class="entry task-entry"
            @click="emit('open', r)"
          >
            <span class="row-info">
              <strong class="row-title">{{ r.title }}</strong>
              <span class="row-meta">
                <span>{{ r.projectName }} · {{ r.assigneeDisplayName }}</span>
                <span class="status-tag" :class="'status-' + (r.statusCategory || r.status)">{{ statusLabel(r.status, r.statusName) }}</span>
                <span v-if="r.estimatedPoints != null || (r.spentPoints ?? 0) > 0" class="pts-meta">
                  {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
                </span>
                <span v-if="r.isOverdue" class="warn-pill warn-red">已逾期</span>
                <span v-if="r.needsReassignment" class="warn-pill warn-amber">需改派</span>
              </span>
            </span>

            <span class="track" :style="span(r)">
              <span
                v-for="i in ticks"
                :key="'g-' + i"
                class="grid-line"
                :style="{ left: (100 * (i + 0.5)) / days + '%' }"
                aria-hidden="true"
              />
              <span v-if="todayPercent" class="today-line" :style="{ left: todayPercent }" aria-hidden="true" />

              <span
                v-if="r.plannedStartDate && r.dueDate"
                class="bar"
                :class="barTone(r)"
                :title="r.plannedStartDate + ' 至 ' + r.dueDate"
              >
                <span v-if="r.plannedStartDate < from" class="left" aria-label="起于当前窗口前">‹</span>
                <span class="bar-label">
                  {{ formatShortDate(r.plannedStartDate) }} → {{ formatShortDate(r.dueDate) }}
                </span>
                <span v-if="r.dueDate > to" class="right" aria-label="延续至当前窗口后">›</span>
              </span>
              <span
                v-else
                class="point-wrap"
                :title="pointLabel(r)"
              >
                <span class="bar point" :class="barTone(r)" />
                <small class="point-label">{{ pointLabel(r, true) }}</small>
              </span>
            </span>
          </button>
        </template>

        <template v-else>
          <template v-for="group in groups" :key="group.assigneeId ?? 'unassigned'">
            <div class="entry group-entry">
              <button
                type="button"
                class="group-toggle"
                :aria-expanded="!collapsedIds.has(group.assigneeId)"
                @click="toggleGroup(group.assigneeId)"
              >
                <span
                  class="group-chevron"
                  :class="{ expanded: !collapsedIds.has(group.assigneeId) }"
                  aria-hidden="true"
                >
                  <svg viewBox="0 0 12 12" fill="none">
                    <path
                      d="M4.25 2.75L7.75 6L4.25 9.25"
                      stroke="currentColor"
                      stroke-width="1.5"
                      stroke-linecap="round"
                      stroke-linejoin="round"
                    />
                  </svg>
                </span>
                <span
                  class="avatar-dot"
                  :class="avatarTone(group.assigneeId || group.assigneeDisplayName)"
                  aria-hidden="true"
                >
                  {{ avatarChar(group.assigneeDisplayName) }}
                </span>
                <span class="group-name">{{ group.assigneeDisplayName }}</span>
                <span class="group-count">{{ group.taskCount }} 项</span>
                <span v-if="(group.estimatedPoints ?? 0) > 0 || (group.spentPoints ?? 0) > 0" class="group-count">
                  {{ formatPoints(group.spentPoints ?? 0) }}/{{ formatPoints(group.estimatedPoints ?? 0) }} 点
                </span>
                <span class="group-risks">
                  <span
                    v-for="(part, idx) in groupRiskParts(group)"
                    :key="idx"
                    class="risk-item"
                    :class="'risk-' + part.tone"
                  >
                    {{ part.text }}
                  </span>
                </span>
              </button>

              <div class="track group-track" :style="spanDates(group.spanStart, group.spanEnd)">
                <span
                  v-for="i in ticks"
                  :key="'gg-' + i"
                  class="grid-line"
                  :style="{ left: (100 * (i + 0.5)) / days + '%' }"
                  aria-hidden="true"
                />
                <span v-if="todayPercent" class="today-line" :style="{ left: todayPercent }" aria-hidden="true" />

                <span
                  class="summary-bar"
                  :class="{
                    'is-collapsed': collapsedIds.has(group.assigneeId),
                    'has-overdue': group.overdueCount > 0,
                  }"
                  :title="`总占期 ${group.spanStart} 至 ${group.spanEnd}`"
                >
                  <span v-if="group.spanStart < from" class="left" aria-label="起于当前窗口前">‹</span>
                  <span class="summary-bar-label">
                    <template v-if="collapsedIds.has(group.assigneeId)">
                      {{ group.taskCount }} 项 · {{ formatShortDate(group.spanStart) }} → {{ formatShortDate(group.spanEnd) }}
                    </template>
                    <template v-else>
                      总占期 {{ formatShortDate(group.spanStart) }} ~ {{ formatShortDate(group.spanEnd) }}
                    </template>
                  </span>
                  <span v-if="group.spanEnd > to" class="right" aria-label="延续至当前窗口后">›</span>
                </span>
              </div>
            </div>

            <template v-if="!collapsedIds.has(group.assigneeId)">
              <button
                v-for="r in group.items"
                :key="group.assigneeId + '-' + r.taskId"
                type="button"
                class="entry task-entry is-child"
                @click="emit('open', r)"
              >
                <span class="row-info">
                  <strong class="row-title">{{ r.title }}</strong>
                  <span class="row-meta">
                    <span>{{ r.projectName }}</span>
                    <span class="status-tag" :class="'status-' + (r.statusCategory || r.status)">{{ statusLabel(r.status, r.statusName) }}</span>
                    <span v-if="r.estimatedPoints != null || (r.spentPoints ?? 0) > 0" class="pts-meta">
                      {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
                    </span>
                    <span v-if="r.isOverdue" class="warn-pill warn-red">已逾期</span>
                    <span v-if="r.needsReassignment" class="warn-pill warn-amber">需改派</span>
                  </span>
                </span>

                <span class="track" :style="span(r)">
                  <span
                    v-for="i in ticks"
                    :key="'cg-' + i"
                    class="grid-line"
                    :style="{ left: (100 * (i + 0.5)) / days + '%' }"
                    aria-hidden="true"
                  />
                  <span v-if="todayPercent" class="today-line" :style="{ left: todayPercent }" aria-hidden="true" />

                  <span
                    v-if="r.plannedStartDate && r.dueDate"
                    class="bar"
                    :class="barTone(r)"
                    :title="r.plannedStartDate + ' 至 ' + r.dueDate"
                  >
                    <span v-if="r.plannedStartDate < from" class="left" aria-label="起于当前窗口前">‹</span>
                    <span class="bar-label">
                      {{ formatShortDate(r.plannedStartDate) }} → {{ formatShortDate(r.dueDate) }}
                    </span>
                    <span v-if="r.dueDate > to" class="right" aria-label="延续至当前窗口后">›</span>
                  </span>
                  <span v-else class="point-wrap" :title="pointLabel(r)">
                    <span class="bar point" :class="barTone(r)" />
                    <small class="point-label">{{ pointLabel(r, true) }}</small>
                  </span>
                </span>
              </button>

              <div v-if="group.itemsTruncated" class="truncated-row" role="status">
                当前时间窗仅展示前 {{ group.items.length }} 项（共 {{ group.taskCount }} 项任务）
              </div>
            </template>
          </template>
        </template>
      </div>
    </div>
  </section>
</template>

<style scoped>
.gantt {
  display: grid;
  gap: 10px;
  min-width: 0;
}

.calendar-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 14px;
}

.actions-left,
.actions-right,
.nav-group,
.legend {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.segmented-group {
  display: inline-flex;
  align-items: center;
  height: var(--ctrl-h, 28px);
  padding: 2px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--canvas);
}

.seg-btn {
  display: inline-flex;
  align-items: center;
  height: calc(var(--ctrl-h, 28px) - 6px);
  min-height: 22px;
  padding: 0 10px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.seg-btn[aria-pressed='true'] {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: 0 1px 2px rgba(16, 24, 40, 0.08);
}

.nav-group {
  gap: 4px;
}

.nav-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.nav-btn:hover {
  border-color: var(--line-strong);
  background: var(--canvas);
}

.today-btn {
  border-color: #b6d3cf;
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.range-title {
  color: var(--ink);
  font-size: 13px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.legend {
  gap: 10px;
  color: var(--muted);
  font-size: 11.5px;
}

.legend-item {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  white-space: nowrap;
}

.legend-dot {
  width: 7px;
  height: 7px;
  border-radius: 999px;
}

.dot-plan { background: var(--accent); }
.dot-overdue { background: var(--danger); }
.dot-span { background: #b8ddd3; border: 1px solid #8cc7b8; }

.legend-diamond {
  width: 7px;
  height: 7px;
  background: #64748b;
  transform: rotate(45deg);
  border-radius: 1px;
}

.gantt-total {
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.gantt-empty {
  margin: 0;
  padding: 20px 4px;
  color: var(--muted);
  font-size: 13px;
}

.scroll {
  overflow-x: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.timeline {
  min-width: 720px;
}

.entry {
  display: grid;
  grid-template-columns: minmax(260px, 31%) 1fr;
  align-items: stretch;
  width: 100%;
  text-align: left;
  border: 0;
  border-bottom: 1px solid var(--line-soft);
  background: transparent;
  padding: 0;
}

.entry:last-child {
  border-bottom: 0;
}

.entry.header {
  background: var(--sidebar);
  border-bottom: 1px solid var(--line);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
}

.header-left {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 9px 12px;
  border-right: 1px solid var(--line);
}

.expand-toggle-btn {
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 11.5px;
  font-weight: 600;
  padding: 2px 6px;
  min-height: 22px;
  border-radius: 4px;
}

.expand-toggle-btn:hover {
  background: var(--accent-soft);
}

.axis {
  position: relative;
  min-height: 36px;
  overflow: hidden;
}

.axis-tick {
  position: absolute;
  top: 50%;
  transform: translate(-50%, -50%);
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}

.axis-tick.is-first {
  transform: translate(0, -50%);
}

.axis-tick.is-last {
  transform: translate(-100%, -50%);
}

.today-pill {
  position: absolute;
  top: 50%;
  transform: translate(-50%, -50%);
  z-index: 2;
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--accent);
  color: #fff;
  font-size: 11px;
  font-weight: 650;
  white-space: nowrap;
}

.task-entry {
  cursor: pointer;
  transition: background-color 0.12s ease;
}

.task-entry:hover {
  background: #fafcfb;
}

.row-info {
  display: grid;
  gap: 3px;
  padding: 10px 12px;
  border-right: 1px solid var(--line-soft);
  min-width: 0;
}

.task-entry.is-child .row-info {
  padding-left: 32px;
}

.row-title {
  color: var(--ink);
  font-size: 13px;
  font-weight: 600;
  line-height: 1.35;
  overflow-wrap: anywhere;
}

.task-entry:hover .row-title {
  color: var(--accent);
}

.row-meta {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px;
  color: var(--muted);
  font-size: 11.5px;
}

.status-tag {
  display: inline-flex;
  align-items: center;
  padding: 0 6px;
  border-radius: 4px;
  font-size: 10.5px;
  font-weight: 600;
}

.status-todo { background: #f3f4f6; color: #4b5563; }
.status-in_progress { background: var(--accent-soft); color: var(--accent); }
.status-done { background: #ecfdf3; color: #15803d; }
.status-canceled { background: #f4f4f5; color: #71717a; }

.warn-pill {
  display: inline-flex;
  align-items: center;
  padding: 0 5px;
  border-radius: 4px;
  font-size: 10.5px;
  font-weight: 600;
}

.warn-red { background: #fef2f2; color: var(--danger); }
.warn-amber { background: #fef3c7; color: #b45309; }

.track {
  position: relative;
  display: block;
  min-height: 46px;
  overflow: hidden;
}

.grid-line {
  position: absolute;
  top: 0;
  bottom: 0;
  width: 1px;
  background: var(--line-soft);
  pointer-events: none;
}

.today-line {
  position: absolute;
  top: 0;
  bottom: 0;
  width: 1.5px;
  background: rgba(11, 107, 95, 0.35);
  pointer-events: none;
  z-index: 1;
}

.bar {
  position: absolute;
  top: 50%;
  left: var(--left);
  width: var(--width);
  transform: translateY(-50%);
  min-width: 18px;
  height: 22px;
  padding: 0 7px;
  border-radius: 6px;
  background: var(--accent);
  color: #fff;
  font-size: 11px;
  font-weight: 600;
  display: inline-flex;
  align-items: center;
  justify-content: space-between;
  gap: 4px;
  overflow: hidden;
  white-space: nowrap;
  z-index: 2;
}

.bar-in_progress { background: #0b6b5f; }
.bar-todo { background: #64748b; }
.bar-done { background: #15803d; }
.bar-canceled { background: #9ca3af; }
.bar-overdue { background: #b42318; }

.bar-label {
  overflow: hidden;
  text-overflow: ellipsis;
  font-variant-numeric: tabular-nums;
}

.left,
.right {
  flex: none;
  font-weight: 700;
  font-size: 13px;
  line-height: 1;
}

.point-wrap {
  position: absolute;
  top: 50%;
  left: calc(var(--left) + var(--width) / 2);
  transform: translate(-50%, -50%);
  display: inline-flex;
  align-items: center;
  gap: 6px;
  z-index: 2;
  white-space: nowrap;
}

.bar.point {
  position: static;
  transform: rotate(45deg);
  width: 10px;
  min-width: 10px;
  height: 10px;
  padding: 0;
  border-radius: 2px;
}

.point-label {
  color: var(--muted);
  font-size: 11px;
  font-variant-numeric: tabular-nums;
}

.group-entry {
  background: #f9fafb;
  border-bottom: 1px solid var(--line);
}

.group-toggle {
  display: flex;
  align-items: center;
  gap: 7px;
  width: 100%;
  min-height: 40px;
  padding: 6px 12px;
  border: 0;
  border-right: 1px solid var(--line);
  background: transparent;
  color: var(--ink);
  text-align: left;
  flex-wrap: wrap;
}

.group-toggle:hover {
  background: #f2f5f4;
}

.group-chevron {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 14px;
  height: 14px;
  color: var(--muted);
  flex: none;
}

.group-chevron svg {
  display: block;
  width: 12px;
  height: 12px;
  transition: transform 0.14s ease;
}

.group-chevron.expanded svg {
  transform: rotate(90deg);
}

.avatar-dot {
  display: inline-grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 650;
  flex: none;
}

.tone-teal { background: #e3f2ee; color: #0b6b5f; }
.tone-blue { background: #e8f1fd; color: #1d4ed8; }
.tone-violet { background: #f1ebfe; color: #6d28d9; }
.tone-amber { background: #fef3c7; color: #b45309; }
.tone-emerald { background: #dcfce7; color: #15803d; }

.group-name {
  font-size: 13px;
  font-weight: 650;
  color: var(--ink);
}

.group-count {
  padding: 1px 6px;
  border-radius: 999px;
  background: #eef1f3;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.group-risks {
  margin-left: auto;
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  font-size: 11.5px;
  font-weight: 550;
}

.risk-danger { color: var(--danger); }
.risk-warn { color: #b45309; }
.risk-muted { color: var(--muted); font-variant-numeric: tabular-nums; }

.group-track {
  min-height: 40px;
}

.summary-bar {
  position: absolute;
  top: 50%;
  left: var(--left);
  width: var(--width);
  transform: translateY(-50%);
  min-width: 20px;
  height: 20px;
  padding: 0 8px;
  border: 1px solid #badcd2;
  border-radius: 999px;
  background: #e1f1ec;
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
  display: inline-flex;
  align-items: center;
  justify-content: space-between;
  gap: 4px;
  overflow: hidden;
  white-space: nowrap;
  z-index: 2;
}

.summary-bar.is-collapsed {
  border-color: var(--accent);
  background: var(--accent);
  color: #fff;
}

.summary-bar.is-collapsed.has-overdue {
  border-color: var(--danger);
  background: var(--danger);
}

.summary-bar-label {
  overflow: hidden;
  text-overflow: ellipsis;
  font-variant-numeric: tabular-nums;
}

.truncated-row {
  padding: 7px 14px 7px 32px;
  background: #fffbeb;
  border-bottom: 1px solid var(--line-soft);
  color: #92400e;
  font-size: 12px;
}

.gantt.is-compact .segmented-group {
  height: auto;
}

.gantt.is-compact .seg-btn,
.gantt.is-compact .nav-btn,
.gantt.is-compact .expand-toggle-btn,
.gantt.is-compact .group-toggle {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: 14px;
}

.gantt.is-compact .timeline {
  min-width: 620px;
}

.gantt.is-compact .entry {
  grid-template-columns: 185px 1fr;
}
</style>
