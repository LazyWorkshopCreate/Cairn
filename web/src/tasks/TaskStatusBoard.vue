<script setup lang="ts">
import { computed, ref } from 'vue'
import { layoutState } from '../mobile/layout'
import TaskStatusMark from './TaskStatusMark.vue'
import { formatShortDate, formatWorkloadSummary, statusLabel, type Bucket, type Row, type Status } from './tasksApi'

const props = defineProps<{
  buckets: Bucket[]
  scope?: string
  meId?: string
  writableProjectIds: string[]
  mixedWorkflows?: boolean
  busy: boolean
}>()
const emit = defineEmits<{
  open: [row: Row]
  transition: [row: Row, target?: Status]
  more: [status: Status]
}>()

const compact = computed(() => layoutState.level === 'compact')
const drag = ref<Row>()
const hover = ref<Status>()

function canDrag(row: Row) {
  return !compact.value && !props.mixedWorkflows && props.buckets.length > 1 &&
    props.writableProjectIds.includes(row.projectId)
}

function startDrag(event: DragEvent, row: Row) {
  if (!canDrag(row)) return
  drag.value = row
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('application/x-cairn-task', 'move')
  }
}

function endDrag() {
  drag.value = undefined
  hover.value = undefined
}

function dragOver(event: DragEvent, status: Status) {
  if (!drag.value || drag.value.status === status) {
    hover.value = undefined
    return
  }
  event.preventDefault()
  hover.value = status
}

function drop(event: DragEvent, status: Status) {
  const row = drag.value
  endDrag()
  if (!row || row.status === status || !canDrag(row)) return
  event.preventDefault()
  // Use the same confirmation, workflow validation, required notes and If-Match as the status button.
  emit('transition', row, status)
}
</script>

<template>
  <div class="buckets" :class="{ 'is-compact': compact }" aria-label="任务看板">
    <section v-for="b in buckets" :key="b.status" class="bucket" :class="{ target: hover === b.status }"
      @dragover="dragOver($event, b.status)" @drop="drop($event, b.status)">
      <header class="bucket-head">
        <h3>
          <TaskStatusMark :category="b.statusCategory ?? b.status" :color="b.statusColor" />
          <span class="bucket-title">{{ statusLabel(b.status, b.statusName) }}</span>
          <small class="bucket-count">{{ b.totalCount }}</small>
        </h3>
      </header>
      <div class="bucket-cards">
        <article v-for="r in b.items" :key="r.taskId" class="task-card"
          :draggable="canDrag(r)" @dragstart="startDrag($event, r)" @dragend="endDrag">
          <button type="button" class="card-title" @click="emit('open', r)">
            {{ r.title }}
          </button>
          <div class="card-tags">
            <span v-for="tag in r.tags" :key="tag" class="tag-pill">{{ tag }}</span>
            <span v-if="r.isOverdue" class="warn-pill">已逾期</span>
            <span v-if="r.needsReassignment" class="warn-pill">需改派</span>
            <span v-if="r.attachmentCount">附件 {{ r.attachmentCount }}</span>
            <span v-if="mixedWorkflows">{{ statusLabel(r.status, r.statusName) }}</span>
          </div>
          <p v-if="r.latestProgress" class="card-progress">{{ r.latestProgress }}</p>
          <p v-if="scope !== r.projectId || meId !== r.assigneeId" class="card-context"
            :title="r.projectName + ' · ' + r.assigneeDisplayName">
            {{ [scope !== r.projectId && r.projectName, meId !== r.assigneeId && (r.assigneeDisplayName || '未安排')].filter(Boolean).join(' · ') }}
          </p>
          <footer class="card-foot">
            <button v-if="writableProjectIds.includes(r.projectId)" type="button" class="card-action-btn"
              :title="'更新状态 · ' + statusLabel(r.status, r.statusName)"
              :aria-label="'更改「' + r.title + '」的状态，当前' + statusLabel(r.status, r.statusName)"
              @click="emit('transition', r)">
              <TaskStatusMark :category="r.statusCategory ?? r.status" :color="r.statusColor" />
            </button>
            <span class="card-due" :class="{ overdue: r.isOverdue }" :title="r.dueDate ?? '未设截止日期'">
              {{ r.dueDate ? formatShortDate(r.dueDate) : '未排期' }}
            </span>
            <span v-if="r.estimatedPoints != null || r.spentPoints" class="points"
              :class="{ overrun: r.estimatedPoints != null && (r.spentPoints ?? 0) > r.estimatedPoints }"
              title="已消耗 / 预估">
              {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
            </span>
          </footer>
        </article>
        <p v-if="!b.totalCount" class="empty">暂无任务</p>
        <button v-if="b.nextCursor" type="button" class="bucket-more" :disabled="busy" @click="emit('more', b.status)">
          更多{{ statusLabel(b.status, b.statusName) }}任务
        </button>
      </div>
    </section>
  </div>
</template>

<style scoped>
.buckets {
  display: grid;
  grid-auto-flow: column;
  grid-auto-columns: minmax(224px, 1fr);
  grid-template-rows: minmax(0, 1fr);
  align-items: start;
  gap: 16px;
  overflow-x: auto;
  padding-bottom: 12px;
  max-height: max(280px, calc(100dvh - 216px));
}
.bucket {
  min-width: 0;
  max-height: 100%;
  display: flex;
  flex-direction: column;
  border-radius: 8px;
  background: var(--canvas);
}
.bucket.target {
  background: var(--accent-soft);
  outline: 2px dashed var(--accent);
  outline-offset: -2px;
}
.bucket-head h3 {
  display: flex;
  align-items: center;
  min-height: 50px;
  gap: 10px;
  padding: 0 18px;
  margin: 0;
  font-size: 13px;
  font-weight: 600;
}
.bucket-title { overflow-wrap: anywhere; }
.bucket-count, .card-foot, .card-context, .card-tags {
  color: var(--task-quiet, #5a6572);
  font-size: 12px;
  font-weight: 400;
  font-variant-numeric: tabular-nums;
}
.bucket-cards {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 10px;
  padding: 2px 10px 12px;
  overflow-y: auto;
}
.task-card {
  min-width: 0;
  padding: 10px 14px 6px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--surface);
  overflow-wrap: anywhere;
}
.task-card[draggable="true"] { cursor: grab; }
.task-card:hover { border-color: var(--control-edge, #758781); }
.card-title, .bucket-more, .card-action-btn {
  width: 100%;
  min-height: 34px;
  border: 0;
  border-radius: var(--control-radius);
  padding: 0;
  font-size: 13px;
  font-weight: 600;
  color: var(--ink);
  background: transparent;
  text-align: left;
  overflow-wrap: anywhere;
}
.card-title:hover, .bucket-more { color: var(--accent); }
.bucket-more { text-align: center; }
.card-tags, .card-foot { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
.card-tags:not(:empty) { margin: 4px 0 8px; }
.card-tags span { padding: 2px 6px; background: var(--canvas); border-radius: 4px; }
.card-tags .warn-pill { background: #fbeceb; color: #8c2424; }
.card-context { margin: 4px 0; text-overflow: ellipsis; white-space: nowrap; overflow: hidden; }
.card-progress {
  display: -webkit-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
  overflow: hidden;
  margin: 6px 0;
  color: var(--ink-2);
}
.card-action-btn { display: grid; place-items: center; width: 34px; margin-left: -9px; }
.card-action-btn:hover { background: var(--accent-soft); }
.card-foot { min-height: 34px; }
.points { margin-left: auto; }
.overdue, .overrun { color: var(--danger); }
.empty { margin: 0; text-align: center; padding: 32px 12px; color: var(--task-quiet, #5a6572); }
.buckets.is-compact { grid-auto-columns: minmax(min(270px, 92%), 1fr); gap: 10px; }
.is-compact .card-title, .is-compact .bucket-more, .is-compact .bucket-head h3 { font-size: 16px; min-height: var(--tap-min); }
.is-compact .card-action-btn { min-height: var(--tap-min); width: var(--tap-min); margin-left: -12px; }
</style>
