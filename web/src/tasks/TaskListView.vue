<script setup lang="ts">
import { computed } from 'vue'
import { layoutState } from '../mobile/layout'
import TaskStatusMark from './TaskStatusMark.vue'
import {
  DEFAULT_TASK_COLUMNS,
  formatDateTime,
  formatShortDate,
  formatWorkloadSummary,
  statusLabel,
  TASK_COLUMN_LABELS,
  type Row,
  type TaskColumnKey,
  type TaskColumnPreference,
} from './tasksApi'

const props = defineProps<{
  rows: Row[]
  scope?: string
  meId?: string
  columns?: TaskColumnPreference[]
  writableProjectIds?: string[]
}>()

defineEmits<{
  open: [row: Row]
  transition: [row: Row]
  'open-requirement': [projectId: string, requirementId: string]
}>()

const compact = computed(() => layoutState.level === 'compact')
const effectiveColumns = computed(() => props.columns?.length ? props.columns : DEFAULT_TASK_COLUMNS)
const visible = (key: TaskColumnKey) => effectiveColumns.value.find(col => col.key === key)?.visible ?? true
// Default layout groups related fields. Explicit column preferences retain their order and visibility.
const grouped = computed(() => effectiveColumns.value.length === DEFAULT_TASK_COLUMNS.length &&
  effectiveColumns.value.every(({ key, visible }, i) =>
    key === DEFAULT_TASK_COLUMNS[i]?.key && visible === DEFAULT_TASK_COLUMNS[i]?.visible))
type Column = Exclude<TaskColumnKey, 'latestProgress' | 'tags'> | 'requirement'
const displayColumns = computed<Column[]>(() => {
  if (grouped.value) return ['status', 'title', 'requirement', 'dueDate', 'workload']
  return effectiveColumns.value.flatMap(col =>
    col.visible && col.key !== 'latestProgress' && col.key !== 'tags' ? [col.key] : [])
})
function columnLabel(key: Column) {
  if (key === 'requirement') return '所属需求'
  if (!grouped.value && key === 'title' && visible('latestProgress')) return '任务名称与最新进展'
  return TASK_COLUMN_LABELS[key]
}
</script>

<template>
  <div class="task-table-wrap" :class="{ 'is-compact': compact, grouped }">
    <table class="task-table">
      <thead>
        <tr>
          <th v-for="col in displayColumns" :key="col" scope="col" :class="'col-' + col">
            {{ columnLabel(col) }}
          </th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="r in rows" :key="r.taskId" class="task-row">
          <td v-for="col in displayColumns" :key="col" :class="'cell-' + col" :data-label="columnLabel(col)">
            <template v-if="col === 'title'">
              <div class="title-line">
                <button type="button" class="title-link" :title="[r.title, r.projectName, r.assigneeDisplayName].join(' · ')" @click="$emit('open', r)">{{ r.title }}</button>
                <button v-if="!grouped && r.requirementId && r.requirementTitle"
                  type="button" class="req-chip" :title="'查看所属需求：' + r.requirementTitle"
                  @click="$emit('open-requirement', r.projectId, r.requirementId)">
                  需求：{{ r.requirementTitle }}
                </button>
                <template v-if="visible('tags')">
                  <span v-for="tag in r.tags" :key="tag" :title="tag" class="tag-pill">
                    {{ grouped ? tag : '# ' + tag }}
                  </span>
                </template>
                <span v-if="r.attachmentCount" class="att-count">附件 {{ r.attachmentCount }}</span>
              </div>
              <div v-if="grouped && (r.projectId !== scope || r.assigneeId !== meId || r.needsReassignment)" class="secondary-line">
                <span v-if="r.projectId !== scope" :title="r.projectName">{{ r.projectName }}</span>
                <span v-if="r.assigneeId !== meId">{{ r.assigneeDisplayName || '未安排' }}</span>
                <span v-if="r.needsReassignment" class="warning">需改派</span>
              </div>
              <p v-if="visible('latestProgress') && r.latestProgress" class="progress-sub" :title="r.latestProgress">
                {{ r.latestProgress }}
              </p>
            </template>

            <template v-else-if="col === 'requirement'">
              <button v-if="r.requirementId && r.requirementTitle"
                type="button" class="req-chip" :title="'查看所属需求：' + r.requirementTitle"
                @click="$emit('open-requirement', r.projectId, r.requirementId)">
                <span class="sr-only">需求：</span>{{ r.requirementTitle }}
              </button>
              <span v-else>独立任务</span>
            </template>

            <template v-else-if="col === 'status'">
              <button v-if="writableProjectIds?.includes(r.projectId)" type="button" class="state-button"
                :aria-label="'更改「' + r.title + '」的状态，当前' + statusLabel(r.status, r.statusName)"
                :title="'更新状态 · ' + statusLabel(r.status, r.statusName)" @click="$emit('transition', r)">
                <TaskStatusMark :category="r.statusCategory ?? r.status" :color="r.statusColor" />
                <span>{{ statusLabel(r.status, r.statusName) }}</span>
              </button>
              <span v-else class="state-label">
                <TaskStatusMark :category="r.statusCategory ?? r.status" :color="r.statusColor" />
                <span>{{ statusLabel(r.status, r.statusName) }}</span>
              </span>
            </template>

            <template v-else-if="col === 'project'">{{ r.projectName }}</template>
            <template v-else-if="col === 'assignee'">
              {{ r.assigneeDisplayName }}
              <span v-if="r.needsReassignment" class="warning">需改派</span>
            </template>
            <span v-else-if="col === 'workload'" class="numeric"
              :class="{ overdue: r.estimatedPoints != null && (r.spentPoints ?? 0) > r.estimatedPoints }"
              title="已消耗 / 预估">
              {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
            </span>
            <span v-else-if="col === 'plannedStartDate'" class="numeric">{{ r.plannedStartDate || '—' }}</span>
            <template v-else-if="col === 'dueDate'">
              <span class="numeric" :class="{ overdue: r.isOverdue }" :title="r.dueDate ?? '未排期'">
                {{ compact && grouped && r.dueDate ? formatShortDate(r.dueDate) : r.dueDate || '未排期' }}
              </span>
              <span v-if="r.isOverdue" class="warning">已逾期</span>
              <small v-if="grouped && r.plannedStartDate" :class="compact ? 'sr-only' : 'secondary-line'">开始于 {{ r.plannedStartDate }}</small>
            </template>
            <span v-else-if="col === 'createdAt'" class="numeric">{{ formatDateTime(r.createdAt) }}</span>
            <span v-else-if="col === 'updatedAt'" class="numeric">{{ formatDateTime(r.updatedAt) }}</span>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
.task-table-wrap {
  width: 100%;
  overflow: auto;
  border-radius: 6px 6px 0 0;
  max-height: max(260px, calc(100dvh - 255px));
}
.task-table {
  width: 100%;
  border-collapse: collapse;
  text-align: left;
  font-size: 13px;
  color: var(--task-quiet, #5a6572);
  font-variant-numeric: tabular-nums;
}
th, td {
  height: 54px;
  padding: 4px 12px;
  border-bottom: 1px solid var(--line);
  vertical-align: middle;
  overflow-wrap: anywhere;
}
th {
  position: sticky;
  top: 0;
  z-index: 1;
  height: 36px;
  background: var(--canvas);
  font-size: 12px;
  font-weight: 500;
  white-space: nowrap;
}
th:first-child, td:first-child { padding-left: 16px; }
th:last-child, td:last-child { padding-right: 16px; }
.task-row:hover { background: var(--canvas); }
.col-status { width: 124px; }
.cell-status { min-width: 106px; }
.col-title, .cell-title { min-width: 205px; max-width: 340px; }
.grouped .cell-title { max-width: 420px; }
.col-requirement { width: 21%; min-width: 126px; }
.cell-requirement { max-width: 220px; }
.col-dueDate { width: 144px; }
.col-workload, .cell-workload { width: 104px; text-align: right; }
.cell-project, .cell-assignee { min-width: 110px; }
.title-line, .secondary-line, .state-label, .state-button {
  display: flex;
  align-items: center;
  gap: 6px 10px;
  min-width: 0;
}
.title-line { flex-wrap: wrap; }
.title-link, .state-button, .req-chip {
  min-height: 28px;
  max-width: 100%;
  color: var(--ink);
  border: 0;
  padding: 0;
  background: transparent;
  text-align: left;
  font-weight: 500;
  overflow-wrap: anywhere;
}
.title-link:hover, .req-chip:hover { color: var(--accent); }
.req-chip { color: var(--task-quiet, #5a6572); font-weight: 400; }
.state-label, .state-button {
  color: var(--ink-2);
  font-weight: 400;
  min-height: 34px;
  gap: 8px;
}
.state-button { padding: 0 8px; margin-left: -8px; border-radius: var(--control-radius); }
.state-button:hover { color: var(--accent); background: var(--accent-soft); }
.secondary-line, .att-count, .progress-sub {
  font-size: 12px;
  line-height: 18px;
  margin: 0;
  max-width: 100%;
}
.progress-sub, .secondary-line span, .tag-pill {
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.secondary-line span + span::before { content: '·'; margin-right: 8px; }
.tag-pill, .warning {
  font-size: 12px;
  border-radius: 4px;
  background: var(--accent-soft);
  color: var(--accent);
  padding: 2px 6px;
  max-width: 100%;
}
.numeric { white-space: nowrap; }
.overdue { color: var(--danger); }
.warning { color: #8c2424; background: #fbeceb; }
.is-compact { max-height: none; overflow: visible; }
.is-compact :is(table, tbody) { display: grid; grid-template-columns: minmax(0, 1fr); }
.is-compact thead { display: none; }
.is-compact .task-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  border-bottom: 1px solid var(--line);
  padding: 8px 0;
  gap: 4px 12px;
}
.is-compact td {
  border: 0;
  min-width: 0;
  width: auto;
  height: auto;
  max-width: 100%;
  padding: 0;
}
.is-compact .cell-title { order: -2; flex-basis: 100%; }
.is-compact .cell-workload { margin-left: auto; }
.is-compact .secondary-line { flex-wrap: wrap; }
.is-compact td:not(.cell-title, .cell-status, .cell-requirement, .cell-workload, .cell-dueDate)::before {
  content: attr(data-label) ' · ';
}
.is-compact .title-link { font-size: 16px; }
.is-compact button { min-height: var(--tap-min, 44px); }
.is-compact.grouped .task-row {
  display: grid;
  grid-template-columns: 44px minmax(0, 1fr) auto;
  gap: 0 4px;
  padding: 3px 0;
}
.is-compact.grouped .cell-status { grid-column: 1; grid-row: 1 / 3; }
.is-compact.grouped .cell-title { grid-column: 2; grid-row: 1; }
.is-compact.grouped .cell-workload { grid-column: 3; grid-row: 1; }
.is-compact.grouped .cell-requirement { grid-column: 2; grid-row: 2; }
.is-compact.grouped .cell-dueDate { grid-column: 3; grid-row: 2; font-size: 12px; text-align: right; }
.is-compact.grouped .title-line { flex-wrap: nowrap; gap: 4px; }
.is-compact.grouped .title-link, .is-compact.grouped .req-chip {
  display: block;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.is-compact.grouped .tag-pill { flex: none; max-width: 30%; }
.is-compact.grouped .title-line:has(.tag-pill + .tag-pill) { flex-wrap: wrap; }
.is-compact.grouped .cell-workload { font-size: 12px; }
.is-compact.grouped .cell-workload .numeric { white-space: normal; }
.is-compact.grouped .cell-status, .is-compact.grouped .cell-title { align-self: center; }
.is-compact.grouped .cell-title { order: initial; }
.is-compact.grouped .secondary-line { gap: 0 8px; }
.is-compact.grouped .cell-dueDate { max-width: 82px; }
.is-compact.grouped .cell-dueDate .warning { display: block; }
.is-compact.grouped .att-count { display: none; }
.is-compact.grouped .state-label, .is-compact.grouped .state-button {
  flex-direction: column;
  width: 44px;
  min-height: 44px;
  margin: 0;
  padding: 4px 0;
  gap: 3px;
  font-size: 12px;
}
</style>
