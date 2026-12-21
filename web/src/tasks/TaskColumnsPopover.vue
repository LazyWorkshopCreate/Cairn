<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { layoutState } from '../mobile/layout'
import {
  TASK_COLUMN_LABELS,
  type TaskColumnKey,
  type TaskColumnPreference,
} from './tasksApi'

const props = defineProps<{
  columns: TaskColumnPreference[]
  saving?: boolean
  disabled?: boolean
  inline?: boolean
}>()

const emit = defineEmits<{
  change: [columns: TaskColumnPreference[]]
  reset: []
}>()

const open = ref(false)
const root = ref<HTMLElement>()
const dragKey = ref<TaskColumnKey | null>(null)
const dragOverKey = ref<TaskColumnKey | null>(null)
const compact = computed(() => layoutState.level === 'compact')

function toggleOpen() {
  if (props.disabled) return
  open.value = !open.value
}

function close() {
  open.value = false
  dragKey.value = null
  dragOverKey.value = null
}

function onDocumentClick(event: MouseEvent) {
  if (!open.value || !root.value) return
  const target = event.target as Node | null
  if (target && !root.value.contains(target)) close()
}

function onKeydown(event: KeyboardEvent) {
  if (open.value && event.key === 'Escape') {
    event.stopPropagation()
    close()
  }
}

onMounted(() => {
  document.addEventListener('click', onDocumentClick)
  document.addEventListener('keydown', onKeydown)
})

onUnmounted(() => {
  document.removeEventListener('click', onDocumentClick)
  document.removeEventListener('keydown', onKeydown)
})

function toggleColumn(key: TaskColumnKey) {
  const target = props.columns.find(col => col.key === key)
  if (!target || target.locked) return
  emit(
    'change',
    props.columns.map(col => (col.key === key ? { ...col, visible: !col.visible } : { ...col })),
  )
}

function moveColumn(index: number, delta: -1 | 1) {
  const nextIndex = index + delta
  if (index <= 0 || nextIndex <= 0 || nextIndex >= props.columns.length) return
  const next = props.columns.map(col => ({ ...col }))
  const [moved] = next.splice(index, 1)
  if (!moved) return
  next.splice(nextIndex, 0, moved)
  emit('change', next)
}

function onDragStart(key: TaskColumnKey, event: DragEvent) {
  if (key === 'title') return
  dragKey.value = key
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', key)
  }
}

function onDragOver(key: TaskColumnKey, event: DragEvent) {
  if (!dragKey.value || key === 'title' || key === dragKey.value) return
  event.preventDefault()
  dragOverKey.value = key
}

function onDrop(targetKey: TaskColumnKey, event: DragEvent) {
  event.preventDefault()
  const sourceKey = dragKey.value
  dragKey.value = null
  dragOverKey.value = null
  if (!sourceKey || sourceKey === targetKey || targetKey === 'title') return
  const next = props.columns.map(col => ({ ...col }))
  const fromIdx = next.findIndex(col => col.key === sourceKey)
  const toIdx = next.findIndex(col => col.key === targetKey)
  if (fromIdx <= 0 || toIdx <= 0) return
  const [moved] = next.splice(fromIdx, 1)
  if (!moved) return
  next.splice(toIdx, 0, moved)
  emit('change', next)
}

function onDragEnd() {
  dragKey.value = null
  dragOverKey.value = null
}

function handleReset() {
  emit('reset')
}
</script>

<template>
  <div ref="root" class="columns-popover" :class="{ 'is-compact': compact, 'is-inline': inline }">
    <button
      v-if="!inline"
      type="button"
      class="columns-trigger" title="列设置" aria-label="列设置"
      :class="{ active: open }"
      :aria-expanded="open"
      aria-haspopup="dialog"
      :disabled="disabled"
      @click="toggleOpen"
    >
      <svg class="columns-icon" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <rect x="2" y="2.5" width="12" height="11" rx="1.5" stroke="currentColor" stroke-width="1.4" />
        <path d="M6 2.5V13.5M10 2.5V13.5" stroke="currentColor" stroke-width="1.3" />
      </svg>
      <span class="sr-only">列设置</span>
    </button>

    <div
      v-if="inline || open"
      class="columns-panel"
      :class="{ 'is-inline-panel': inline }"
      :role="inline ? undefined : 'dialog'"
      :aria-label="inline ? undefined : '自定义显示列'"
    >
      <header class="columns-head">
        <span class="columns-title">自定义显示列</span>
        <button
          type="button"
          class="columns-reset"
          :disabled="saving"
          @click="handleReset"
        >
          恢复默认
        </button>
      </header>

      <ul class="columns-list">
        <li
          v-for="(col, index) in columns"
          :key="col.key"
          class="column-row"
          :class="{
            locked: col.locked,
            dragging: dragKey === col.key,
            'drag-over': dragOverKey === col.key,
          }"
          :draggable="!col.locked && !compact"
          @dragstart="onDragStart(col.key, $event)"
          @dragover="onDragOver(col.key, $event)"
          @drop="onDrop(col.key, $event)"
          @dragend="onDragEnd"
        >
          <label class="column-check">
            <input
              type="checkbox"
              :checked="col.visible"
              :disabled="col.locked || saving"
              @change="toggleColumn(col.key)"
            />
            <span>{{ TASK_COLUMN_LABELS[col.key] }}</span>
          </label>

          <span v-if="col.locked" class="column-locked">固定</span>
          <div v-else class="column-order-tools">
            <button
              type="button"
              class="order-btn"
              :aria-label="'上移' + TASK_COLUMN_LABELS[col.key]"
              :disabled="index <= 1 || saving"
              @click="moveColumn(index, -1)"
            >
              ↑
            </button>
            <button
              type="button"
              class="order-btn"
              :aria-label="'下移' + TASK_COLUMN_LABELS[col.key]"
              :disabled="index >= columns.length - 1 || saving"
              @click="moveColumn(index, 1)"
            >
              ↓
            </button>
            <span v-if="!compact" class="drag-grip" aria-hidden="true">⋮⋮</span>
          </div>
        </li>
      </ul>
    </div>
  </div>
</template>

<style scoped>
.columns-popover {
  position: relative;
  flex: none;
}

.columns-trigger {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 34px;
  padding: 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: 13px;
  font-weight: 550;
  white-space: nowrap;
  transition: background-color 0.14s ease, border-color 0.14s ease, color 0.14s ease;
}

.columns-trigger:hover:not(:disabled),
.columns-trigger.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.columns-icon {
  width: 14px;
  height: 14px;
  flex: none;
}

.columns-panel {
  position: absolute;
  top: calc(100% + 6px);
  right: 0;
  z-index: 40;
  width: 248px;
  max-width: min(290px, calc(100vw - 24px));
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  box-shadow: var(--refined-shadow-pop);
  overflow: hidden;
}

.columns-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 10px 12px;
  border-bottom: 1px solid var(--line);
}

.columns-title {
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 650;
}

.columns-reset {
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
  padding: 2px 6px;
  border-radius: 4px;
  min-height: 24px;
}

.columns-reset:hover:not(:disabled) {
  background: var(--accent-soft);
}

.columns-list {
  list-style: none;
  margin: 0;
  padding: 6px;
  display: grid;
  gap: 2px;
  max-height: 360px;
  overflow-y: auto;
}

.column-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 4px 6px;
  border-radius: 6px;
  border: 1px solid transparent;
}

.column-row:hover {
  background: var(--canvas);
}

.column-row.dragging {
  opacity: 0.5;
}

.column-row.drag-over {
  border-color: var(--accent);
  background: var(--accent-wash);
}

.column-check {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  min-width: 0;
  margin: 0;
  font-size: 12.5px;
  font-weight: 500;
  color: var(--ink);
  cursor: pointer;
}

.column-row.locked .column-check {
  color: var(--muted);
  cursor: default;
}

.column-check input[type='checkbox'] {
  width: 15px;
  height: 15px;
  margin: 0;
  accent-color: var(--accent);
  cursor: inherit;
}

.column-locked {
  color: var(--muted);
  font-size: 11px;
  flex: none;
}

.column-order-tools {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  flex: none;
}

.order-btn {
  display: inline-grid;
  place-items: center;
  width: 22px;
  height: 22px;
  min-height: 22px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 4px;
  background: transparent;
  color: var(--muted);
  font-size: 11px;
  line-height: 1;
}

.order-btn:hover:not(:disabled) {
  border-color: var(--line);
  background: var(--surface);
  color: var(--ink);
}

.order-btn:disabled {
  opacity: 0.3;
}

.drag-grip {
  color: var(--control-edge, #758781);
  font-size: 11px;
  letter-spacing: -1px;
  padding: 0 2px;
  cursor: grab;
  user-select: none;
}

.columns-popover.is-compact .columns-trigger {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}

.columns-popover.is-compact .columns-panel {
  position: fixed;
  left: 12px;
  right: 12px;
  top: auto;
  bottom: calc(12px + var(--safe-bottom, 0px));
  width: auto;
  max-width: none;
  max-height: 75dvh;
  display: flex;
  flex-direction: column;
}

.columns-popover.is-compact .columns-list {
  max-height: none;
  flex: 1;
}

.columns-popover.is-compact .column-row {
  min-height: var(--tap-min, 44px);
  padding: 4px 8px;
}

.columns-popover.is-compact .column-check {
  font-size: 15px;
  min-height: var(--tap-min, 44px);
}

.columns-popover.is-compact .column-check input[type='checkbox'] {
  width: 18px;
  height: 18px;
}

.columns-popover.is-compact .columns-reset {
  min-height: var(--tap-min, 44px);
  padding: 0 10px;
  font-size: 14px;
}

.columns-popover.is-compact .order-btn {
  width: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
  border-color: var(--line);
  background: var(--surface);
  font-size: 15px;
}

.columns-popover.is-inline {
  width: 100%;
}

.columns-popover.is-inline .columns-panel.is-inline-panel {
  position: static;
  width: 100%;
  max-width: none;
  max-height: none;
  padding: 0;
  border: 0;
  border-radius: 0;
  box-shadow: none;
  background: transparent;
}
</style>
