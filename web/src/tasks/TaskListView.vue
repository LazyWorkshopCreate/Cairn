<script setup lang="ts">
import { computed } from 'vue'
import { layoutState } from '../mobile/layout'
import {
  avatarChar,
  avatarTone,
  DEFAULT_TASK_COLUMNS,
  formatDateTime,
  formatWorkloadSummary,
  statusColorClass,
  statusLabel,
  TASK_COLUMN_LABELS,
  type Row,
  type TaskColumnKey,
  type TaskColumnPreference,
} from './tasksApi'

const props = defineProps<{
  rows: Row[]
  columns?: TaskColumnPreference[]
}>()

defineEmits<{
  open: [row: Row]
  'open-requirement': [projectId: string, requirementId: string]
}>()

const compact = computed(() => layoutState.level === 'compact')
const effectiveColumns = computed(() =>
  props.columns?.length ? props.columns : DEFAULT_TASK_COLUMNS,
)
const showLatestProgress = computed(
  () => effectiveColumns.value.find(c => c.key === 'latestProgress')?.visible ?? true,
)
const showTags = computed(
  () => effectiveColumns.value.find(c => c.key === 'tags')?.visible ?? true,
)

type ExtraColumnKey = Exclude<TaskColumnKey, 'title' | 'latestProgress' | 'tags'>

const extraColumns = computed<ExtraColumnKey[]>(() =>
  effectiveColumns.value
    .filter(
      (col): col is TaskColumnPreference & { key: ExtraColumnKey } =>
        col.visible && col.key !== 'title' && col.key !== 'latestProgress' && col.key !== 'tags',
    )
    .map(col => col.key),
)

const titleHeaderLabel = computed(() =>
  showLatestProgress.value ? '任务名称与最新进展' : '任务名称',
)
</script>

<template>
  <div class="task-table-wrap" :class="{ 'is-compact': compact }">
    <table class="task-table">
      <thead>
        <tr>
          <th class="col-title">{{ titleHeaderLabel }}</th>
          <th v-for="col in extraColumns" :key="col" :class="'col-' + col">
            {{ TASK_COLUMN_LABELS[col] }}
          </th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="r in rows" :key="r.taskId" class="task-row">
          <td class="cell-title">
            <div class="title-line">
              <button type="button" class="title-link" @click="$emit('open', r)">
                {{ r.title }}
              </button>
              <button
                v-if="r.requirementId && r.requirementTitle"
                type="button"
                class="req-chip"
                :title="'查看所属需求：' + r.requirementTitle"
                @click.stop="$emit('open-requirement', r.projectId, r.requirementId)"
              >
                需求：{{ r.requirementTitle }}
              </button>
              <template v-if="showTags && r.tags?.length">
                <span v-for="tag in r.tags" :key="tag" class="tag-pill"># {{ tag }}</span>
              </template>
              <span
                v-if="(r.attachmentCount ?? 0) > 0"
                class="att-pill"
                :aria-label="'附件 ' + r.attachmentCount"
                :title="'附件 ' + r.attachmentCount"
              >
                <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
                  <path
                    d="M11.8 4.8L6.6 10a1.7 1.7 0 0 1-2.4-2.4l5.5-5.5a3 3 0 0 1 4.2 4.2l-5.8 5.8a4.3 4.3 0 0 1-6.1-6.1l4.8-4.8"
                    stroke="currentColor"
                    stroke-width="1.35"
                    stroke-linecap="round"
                  />
                </svg>
                {{ r.attachmentCount }}
              </span>
            </div>
            <p
              v-if="showLatestProgress"
              class="progress-sub"
              :class="{ 'is-empty': !r.latestProgress }"
            >
              {{ r.latestProgress || '暂无进展' }}
            </p>
          </td>

          <td
            v-for="col in extraColumns"
            :key="col"
            :class="'cell-' + col"
            :data-label="TASK_COLUMN_LABELS[col]"
          >
            <template v-if="col === 'project'">
              <span class="project-pill">{{ r.projectName }}</span>
            </template>

            <template v-else-if="col === 'status'">
              <span class="status-pill" :class="['status-' + r.status, statusColorClass(r.status, r.statusColor, r.statusCategory)]">
                <span class="status-dot" aria-hidden="true" />
                {{ statusLabel(r.status, r.statusName) }}
              </span>
            </template>

            <template v-else-if="col === 'assignee'">
              <div class="assignee-cell">
                <span class="avatar-dot" :class="avatarTone(r.assigneeId || r.assigneeDisplayName)" aria-hidden="true">
                  {{ avatarChar(r.assigneeDisplayName) }}
                </span>
                <span class="assignee-name">{{ r.assigneeDisplayName }}</span>
                <span v-if="r.needsReassignment" class="warn-pill warn-amber">需改派</span>
              </div>
            </template>

            <template v-else-if="col === 'workload'">
              <span
                class="date-text"
                :class="{
                  muted: r.estimatedPoints == null && !(r.spentPoints && r.spentPoints > 0),
                  overdue: r.estimatedPoints != null && (r.spentPoints ?? 0) > r.estimatedPoints,
                }"
              >
                {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
              </span>
            </template>

            <template v-else-if="col === 'plannedStartDate'">
              <span class="date-text" :class="{ muted: !r.plannedStartDate }">
                {{ r.plannedStartDate || '—' }}
              </span>
            </template>

            <template v-else-if="col === 'dueDate'">
              <div class="due-cell">
                <span class="date-text" :class="{ overdue: r.isOverdue }">{{ r.dueDate || '—' }}</span>
                <span v-if="r.isOverdue" class="warn-pill warn-red">已逾期</span>
              </div>
            </template>

            <template v-else-if="col === 'createdAt'">
              <span class="date-text muted">{{ formatDateTime(r.createdAt) }}</span>
            </template>

            <template v-else-if="col === 'updatedAt'">
              <span class="date-text muted">{{ formatDateTime(r.updatedAt) }}</span>
            </template>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
.task-table-wrap {
  width: 100%;
  overflow-x: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.task-table {
  width: 100%;
  border-collapse: collapse;
  text-align: left;
  font-size: 13px;
}

.task-table thead th {
  padding: 8px 10px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.task-table tbody td {
  padding: 9px 10px;
  border-bottom: 1px solid var(--line-soft);
  vertical-align: middle;
}

.task-table tbody tr:last-child td {
  border-bottom: 0;
}

.req-chip {
  display: inline-flex;
  align-items: center;
  max-width: 240px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  padding: 1px 7px;
  border-radius: 999px;
  border: 1px solid #bae6fd;
  background: #f0f9ff;
  color: #0369a1;
  font-size: 11.5px;
  cursor: pointer;
}

.req-chip:hover {
  background: #e0f2fe;
}

.task-row:hover {
  background: #fafcfb;
}

.col-title,
.cell-title {
  min-width: 200px;
  max-width: clamp(220px, 22vw, 340px);
}

.title-line {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px 6px;
}

.title-link {
  border: 0;
  background: transparent;
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 600;
  line-height: 1.35;
  text-align: left;
  padding: 0;
  min-height: 24px;
  overflow-wrap: anywhere;
}

.title-link:hover {
  color: var(--accent);
}

.tag-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 5px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11px;
  font-weight: 550;
  line-height: 1.5;
  white-space: nowrap;
}

.att-pill {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--canvas);
  color: var(--muted);
  font-size: 11px;
  font-variant-numeric: tabular-nums;
}

.att-pill svg {
  width: 11px;
  height: 11px;
}

.progress-sub {
  margin: 3px 0 0;
  color: var(--muted);
  font-size: 12px;
  line-height: 1.45;
  max-width: clamp(190px, 19vw, 320px);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.progress-sub.is-empty {
  color: #9ca3af;
}

.project-pill {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 6px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
  white-space: nowrap;
}

.status-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 9px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
  flex: none;
}

.status-todo {
  background: #f3f4f6;
  color: #4b5563;
}
.status-todo .status-dot {
  background: #9ca3af;
}

.status-in_progress {
  background: var(--accent-soft);
  color: var(--accent);
}
.status-in_progress .status-dot {
  background: var(--accent);
}

.status-done {
  background: #ecfdf3;
  color: #15803d;
}
.status-done .status-dot {
  background: #16a34a;
}

.status-canceled,
.status-color-gray {
  background: #f4f4f5;
  color: #52525b;
}
.status-canceled .status-dot,
.status-color-gray .status-dot {
  background: #a1a1aa;
}
.status-color-blue {
  background: var(--accent-soft);
  color: var(--accent);
}
.status-color-blue .status-dot {
  background: var(--accent);
}
.status-color-amber {
  background: #fef3c7;
  color: #b45309;
}
.status-color-amber .status-dot {
  background: #d97706;
}
.status-color-purple {
  background: #f3e8ff;
  color: #7e22ce;
}
.status-color-purple .status-dot {
  background: #9333ea;
}
.status-color-green {
  background: #ecfdf3;
  color: #15803d;
}
.status-color-green .status-dot {
  background: #16a34a;
}
.status-color-red {
  background: #fef2f2;
  color: var(--danger);
}
.status-color-red .status-dot {
  background: var(--danger);
}

.assignee-cell {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  white-space: nowrap;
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

.assignee-name {
  color: var(--ink);
  font-size: 12.5px;
}

.due-cell {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  white-space: nowrap;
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

.date-text.overdue {
  color: var(--danger);
  font-weight: 650;
}

.warn-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 5px;
  font-size: 11px;
  font-weight: 600;
  white-space: nowrap;
}

.warn-red {
  background: #fef2f2;
  color: var(--danger);
}

.warn-amber {
  background: #fef3c7;
  color: #b45309;
}

.task-table-wrap.is-compact {
  border: 0;
  border-radius: 0;
  background: transparent;
  overflow: visible;
}

.task-table-wrap.is-compact .task-table,
.task-table-wrap.is-compact .task-table tbody {
  display: grid;
  gap: 10px;
}

.task-table-wrap.is-compact .task-table thead {
  display: none;
}

.task-table-wrap.is-compact .task-row {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px 10px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.task-table-wrap.is-compact .task-table tbody td {
  padding: 0;
  border: 0;
  min-width: 0;
}

.task-table-wrap.is-compact .cell-title {
  grid-column: 1 / -1;
  min-width: 0;
}

.task-table-wrap.is-compact .title-link {
  min-height: var(--tap-min, 44px);
  display: inline-flex;
  align-items: center;
  font-size: 15px;
}

.task-table-wrap.is-compact .progress-sub {
  white-space: normal;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  max-width: none;
}

.task-table-wrap.is-compact td[data-label] {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.task-table-wrap.is-compact td[data-label]::before {
  content: attr(data-label);
  color: var(--muted);
  font-size: 11px;
}

@media (max-width: 760px) {
  .task-table-wrap {
    border: 0;
    background: transparent;
    overflow: visible;
  }

  .task-table thead {
    display: none;
  }

  .task-table,
  .task-table tbody {
    display: grid;
    gap: 10px;
  }

  .task-row {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 8px 10px;
    padding: 12px;
    border: 1px solid var(--line);
    border-radius: 10px;
    background: var(--surface);
  }

  .task-table tbody td {
    padding: 0;
    border: 0;
    min-width: 0;
  }

  .cell-title {
    grid-column: 1 / -1;
    min-width: 0;
  }

  .progress-sub {
    white-space: normal;
  }
}
</style>
