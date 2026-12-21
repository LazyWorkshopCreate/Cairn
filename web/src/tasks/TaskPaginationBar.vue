<script setup lang="ts">
import { computed } from 'vue'
import { layoutState } from '../mobile/layout'
import { ALLOWED_TASK_PAGE_SIZES, type TaskPageSize } from './tasksApi'

const props = defineProps<{
  totalCount: number
  page: number
  pageSize: TaskPageSize
  totalPages: number
  busy?: boolean
  ariaLabel?: string
}>()

const emit = defineEmits<{
  'update:page': [page: number]
  'update:pageSize': [pageSize: TaskPageSize]
}>()

const compact = computed(() => layoutState.level === 'compact')
const safeTotalPages = computed(() => Math.max(1, props.totalPages || 1))
const safePage = computed(() => Math.min(Math.max(1, props.page || 1), safeTotalPages.value))

const rangeText = computed(() => {
  if (props.totalCount <= 0) return '共 0 项'
  const start = (safePage.value - 1) * props.pageSize + 1
  const end = Math.min(props.totalCount, safePage.value * props.pageSize)
  return `共 ${props.totalCount} 项 · 第 ${start}–${end} 项`
})

type PageToken = number | 'ellipsis-left' | 'ellipsis-right'

const pageTokens = computed<PageToken[]>(() => {
  const total = safeTotalPages.value
  const current = safePage.value
  if (total <= 7) {
    return Array.from({ length: total }, (_, idx) => idx + 1)
  }
  const tokens: PageToken[] = [1]
  const left = Math.max(2, current - 1)
  const right = Math.min(total - 1, current + 1)
  if (left > 2) tokens.push('ellipsis-left')
  for (let p = left; p <= right; p += 1) tokens.push(p)
  if (right < total - 1) tokens.push('ellipsis-right')
  tokens.push(total)
  return tokens
})

function onPageSizeChange(event: Event) {
  const value = Number((event.target as HTMLSelectElement).value)
  if (value === 10 || value === 20 || value === 50) {
    emit('update:pageSize', value)
  }
}

function go(next: number) {
  if (props.busy) return
  if (next < 1 || next > safeTotalPages.value || next === safePage.value) return
  emit('update:page', next)
}
</script>

<template>
  <footer class="task-pagination" :class="{ 'is-compact': compact }" :aria-label="ariaLabel || '任务列表分页'">
    <span class="pagination-summary">{{ rangeText }}</span>

    <div class="pagination-controls">
      <select
        class="page-size-select"
        aria-label="每页条数"
        :value="pageSize"
        :disabled="busy"
        @change="onPageSizeChange"
      >
        <option v-for="size in ALLOWED_TASK_PAGE_SIZES" :key="size" :value="size">
          每页 {{ size }} 条
        </option>
      </select>

      <nav class="page-nav" aria-label="页码导航">
        <button
          type="button"
          class="page-btn nav-arrow"
          aria-label="上一页"
          :disabled="busy || safePage <= 1"
          @click="go(safePage - 1)"
        >
          ‹
        </button>

        <template v-for="token in pageTokens" :key="String(token)">
          <span v-if="typeof token !== 'number'" class="page-ellipsis" aria-hidden="true">…</span>
          <button
            v-else
            type="button"
            class="page-btn"
            :class="{ active: token === safePage }"
            :aria-current="token === safePage ? 'page' : undefined"
            :disabled="busy"
            @click="go(token)"
          >
            {{ token }}
          </button>
        </template>

        <button
          type="button"
          class="page-btn nav-arrow"
          aria-label="下一页"
          :disabled="busy || safePage >= safeTotalPages"
          @click="go(safePage + 1)"
        >
          ›
        </button>
      </nav>
    </div>
  </footer>
</template>

<style scoped>
.task-pagination {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 10px 14px;
  padding: 10px 4px 2px;
  color: var(--muted);
  font-size: 12px;
}

.pagination-summary {
  font-variant-numeric: tabular-nums;
}

.pagination-controls {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
}

.page-size-select {
  min-height: var(--ctrl-h, 28px);
  height: var(--ctrl-h, 28px);
  padding: 0 24px 0 8px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background-color: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
}

.page-nav {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

.page-btn {
  display: inline-grid;
  place-items: center;
  min-width: var(--ctrl-btn-icon, 28px);
  height: var(--ctrl-btn-icon, 28px);
  min-height: var(--ctrl-btn-icon, 28px);
  padding: 0 7px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  font-variant-numeric: tabular-nums;
  transition: background-color 0.14s ease, border-color 0.14s ease, color 0.14s ease;
}

.page-btn:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent);
  background: var(--accent-soft);
}

.page-btn.active {
  border-color: var(--accent);
  background: var(--accent);
  color: #fff;
  font-weight: 650;
}

.page-btn.active:hover:not(:disabled) {
  background: var(--accent-hover);
  color: #fff;
}

.page-btn:disabled {
  opacity: 0.4;
}

.page-ellipsis {
  display: inline-grid;
  place-items: center;
  min-width: 20px;
  color: var(--muted);
  user-select: none;
}

.task-pagination.is-compact {
  flex-direction: column;
  align-items: stretch;
  gap: 8px;
}

.task-pagination.is-compact .pagination-controls {
  justify-content: space-between;
}

.task-pagination.is-compact .page-nav {
  flex-wrap: wrap;
  max-width: 100%;
}

.task-pagination.is-compact .page-size-select {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: var(--mobile-font-body, 16px);
}

.task-pagination.is-compact .page-btn {
  min-width: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
