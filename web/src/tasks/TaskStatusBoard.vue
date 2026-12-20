<script setup lang="ts">
import { computed } from 'vue'
import { layoutState } from '../mobile/layout'
import {
  avatarChar,
  avatarTone,
  formatShortDate,
  formatWorkloadSummary,
  statusColorClass,
  statusLabel,
  type Bucket,
  type Row,
  type Status,
} from './tasksApi'

defineProps<{
  buckets: Bucket[]
  writableProjectIds: string[]
  busy: boolean
}>()

defineEmits<{
  open: [row: Row]
  transition: [row: Row]
  more: [status: Status]
}>()

const compact = computed(() => layoutState.level === 'compact')
</script>

<template>
  <div class="buckets" :class="{ 'is-compact': compact }">
    <section
      v-for="b in buckets"
      :key="b.status"
      class="bucket"
      :class="['bucket-' + b.status, statusColorClass(b.status, b.statusColor, b.statusCategory)]"
    >
      <header class="bucket-head">
        <h3>
          <span class="bucket-dot" aria-hidden="true" />
          <span class="bucket-title">{{ statusLabel(b.status, b.statusName) }}</span>
          <small class="bucket-count">{{ b.totalCount }}</small>
        </h3>
      </header>

      <div class="bucket-cards">
        <article v-for="r in b.items" :key="r.taskId" class="task-card">
          <div class="card-meta-top">
            <span class="project-pill">{{ r.projectName }}</span>
            <span v-if="r.isOverdue" class="warn-pill warn-red">已逾期</span>
            <span v-if="r.needsReassignment" class="warn-pill warn-amber">需改派</span>
          </div>

          <button type="button" class="card-title" @click="$emit('open', r)">
            {{ r.title }}
          </button>

          <div v-if="r.tags?.length" class="card-tags">
            <span v-for="tag in r.tags" :key="tag" class="tag-pill"># {{ tag }}</span>
          </div>

          <p v-if="r.latestProgress" class="card-progress">{{ r.latestProgress }}</p>

          <footer class="card-foot">
            <div class="card-assignee">
              <span
                class="avatar-dot"
                :class="avatarTone(r.assigneeId || r.assigneeDisplayName)"
                aria-hidden="true"
              >
                {{ avatarChar(r.assigneeDisplayName) }}
              </span>
              <span class="assignee-name">{{ r.assigneeDisplayName }}</span>
            </div>

            <div class="card-foot-right">
              <span
                v-if="r.estimatedPoints != null || (r.spentPoints ?? 0) > 0"
                class="pts-pill"
                :class="{ overrun: r.estimatedPoints != null && (r.spentPoints ?? 0) > r.estimatedPoints }"
              >
                {{ formatWorkloadSummary(r.estimatedPoints, r.spentPoints) }}
              </span>
              <span
                v-if="(r.attachmentCount ?? 0) > 0"
                class="att-count"
                :title="'附件 ' + r.attachmentCount"
              >
                📎 {{ r.attachmentCount }}
              </span>
              <span class="card-due" :class="{ overdue: r.isOverdue }" :title="r.dueDate ?? '未设截止日期'">
                {{ formatShortDate(r.dueDate) }}
              </span>
            </div>
          </footer>

          <div v-if="writableProjectIds.includes(r.projectId)" class="card-actions">
            <button type="button" class="card-action-btn" @click="$emit('transition', r)">
              更新状态
            </button>
          </div>
        </article>

        <p v-if="!b.totalCount" class="empty">暂无任务</p>
      </div>

      <button
        v-if="b.nextCursor"
        type="button"
        class="bucket-more"
        :disabled="busy"
        @click="$emit('more', b.status)"
      >
        更多{{ statusLabel(b.status, b.statusName) }}任务
      </button>
    </section>
  </div>
</template>

<style scoped>
.buckets {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(240px, 100%), 1fr));
  gap: 12px;
  align-items: start;
}

.bucket {
  display: grid;
  gap: 10px;
  padding: 12px;
  background: var(--sidebar);
  border: 1px solid var(--line);
  border-radius: 10px;
  min-width: 0;
}

.bucket-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.bucket-head h3 {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin: 0;
  font-size: 13px;
  font-weight: 650;
  color: var(--ink);
}

.bucket-dot {
  width: 7px;
  height: 7px;
  border-radius: 999px;
  flex: none;
}

.bucket-todo .bucket-dot,
.bucket.status-color-gray .bucket-dot { background: #9ca3af; }
.bucket-in_progress .bucket-dot,
.bucket.status-color-blue .bucket-dot { background: var(--accent); }
.bucket-done .bucket-dot,
.bucket.status-color-green .bucket-dot { background: #16a34a; }
.bucket-canceled .bucket-dot { background: #a1a1aa; }
.bucket.status-color-amber .bucket-dot { background: #d97706; }
.bucket.status-color-purple .bucket-dot { background: #9333ea; }
.bucket.status-color-red .bucket-dot { background: var(--danger); }

.bucket-in_progress .bucket-title,
.bucket.status-color-blue .bucket-title { color: var(--accent); }
.bucket-done .bucket-title,
.bucket.status-color-green .bucket-title { color: #15803d; }
.bucket.status-color-amber .bucket-title { color: #b45309; }
.bucket.status-color-purple .bucket-title { color: #7e22ce; }
.bucket.status-color-red .bucket-title { color: var(--danger); }

.bucket-count {
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.bucket-cards {
  display: grid;
  gap: 8px;
}

.task-card {
  display: grid;
  gap: 7px;
  padding: 11px 12px;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 8px;
  overflow-wrap: anywhere;
  transition: border-color 0.14s ease, box-shadow 0.14s ease;
}

.task-card:hover {
  border-color: var(--line-strong);
  box-shadow: var(--refined-shadow);
}

.pts-pill {
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--canvas);
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.pts-pill.overrun {
  background: #fef2f2;
  color: var(--danger);
}

.card-meta-top {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px;
}

.project-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--muted);
  font-size: 11px;
  font-weight: 550;
}

.warn-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 5px;
  font-size: 11px;
  font-weight: 600;
}

.warn-red {
  background: #fef2f2;
  color: var(--danger);
}

.warn-amber {
  background: #fef3c7;
  color: #b45309;
}

.card-title {
  background: none;
  border: 0;
  padding: 0;
  text-align: left;
  color: var(--ink);
  font-size: 13px;
  font-weight: 600;
  line-height: 1.4;
  min-height: 22px;
}

.card-title:hover {
  color: var(--accent);
}

.card-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.tag-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 5px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11px;
  font-weight: 550;
}

.card-progress {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
  line-height: 1.45;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}

.card-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding-top: 6px;
  border-top: 1px solid var(--line-soft);
}

.card-assignee {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}

.avatar-dot {
  display: inline-grid;
  place-items: center;
  width: 20px;
  height: 20px;
  border-radius: 999px;
  font-size: 10.5px;
  font-weight: 650;
  flex: none;
}

.tone-teal { background: #e3f2ee; color: #0b6b5f; }
.tone-blue { background: #e8f1fd; color: #1d4ed8; }
.tone-violet { background: #f1ebfe; color: #6d28d9; }
.tone-amber { background: #fef3c7; color: #b45309; }
.tone-emerald { background: #dcfce7; color: #15803d; }

.assignee-name {
  color: var(--ink-2);
  font-size: 12px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.card-foot-right {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  flex: none;
}

.att-count {
  color: var(--muted);
  font-size: 11px;
}

.card-due {
  color: var(--muted);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}

.card-due.overdue {
  color: var(--danger);
  font-weight: 650;
}

.card-actions {
  display: flex;
  justify-content: flex-end;
  padding-top: 2px;
}

.card-action-btn {
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
  padding: 2px 6px;
  min-height: var(--ctrl-btn-icon, 24px);
  border-radius: 4px;
}

.card-action-btn:hover {
  background: var(--accent-soft);
}

.empty {
  margin: 0;
  padding: 10px 4px;
  color: var(--muted);
  font-size: 12px;
}

.bucket-more {
  width: 100%;
  min-height: var(--ctrl-h, 30px);
  padding: 5px 10px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
}

.bucket-more:hover:not(:disabled) {
  border-color: var(--accent);
  background: var(--accent-soft);
}

.buckets.is-compact {
  grid-template-columns: 1fr;
}

.buckets.is-compact .card-title {
  min-height: var(--tap-min, 44px);
  display: flex;
  align-items: center;
  font-size: 15px;
}

.buckets.is-compact .card-action-btn,
.buckets.is-compact .bucket-more {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
