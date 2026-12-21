<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import type { ClientRectLike } from './annotationLayer'
import { computeFloatingPosition } from './floatingPosition'

const props = withDefaults(
  defineProps<{
    mode: 'hidden' | 'prompt' | 'compose'
    selection: { quote: string; rect?: ClientRectLike } | null
    busy?: boolean
    error?: string
  }>(),
  {
    busy: false,
    error: '',
  },
)

const emit = defineEmits<{
  startCompose: []
  submit: [body: string]
  cancel: []
}>()

const body = ref('')
const inputRef = ref<HTMLTextAreaElement | null>(null)

const positionStyle = computed(() => {
  const size = props.mode === 'compose' ? { width: 340, height: 176 } : { width: 108, height: 38 }
  const pos = computeFloatingPosition(props.selection?.rect, size)
  return { left: `${pos.left}px`, top: `${pos.top}px` }
})

const canSubmit = computed(() => body.value.trim().length > 0 && !props.busy)

watch(
  () => props.mode,
  async next => {
    if (next === 'compose') {
      body.value = ''
      await nextTick()
      inputRef.value?.focus({ preventScroll: true })
    } else if (next === 'hidden') {
      body.value = ''
    }
  },
)

function handleSubmit(): void {
  const trimmed = body.value.trim()
  if (!trimmed || props.busy) return
  emit('submit', trimmed)
}

function onComposeKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    emit('cancel')
    return
  }
  if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
    event.preventDefault()
    handleSubmit()
  }
}
</script>

<template>
  <Teleport to="body">
    <div
      v-if="mode === 'prompt' && selection"
      class="selection-comment-pill"
      :style="positionStyle"
      role="toolbar"
      aria-label="选中文字批注操作"
    >
      <button
        type="button"
        class="selection-pill-btn"
        aria-label="评论"
        title="评论 (C)"
        @mousedown.prevent
        @click="emit('startCompose')"
      >
        <svg viewBox="0 0 24 24" fill="none" aria-hidden="true">
          <path d="M4 5h16v11H9l-5 4V5z" />
          <path d="M8 9.5h8M8 12.5h5" />
        </svg>
        <span>评论</span>
        <kbd class="selection-pill-key" aria-hidden="true">C</kbd>
      </button>
    </div>

    <div
      v-else-if="mode === 'compose' && selection"
      class="selection-comment-bubble"
      :style="positionStyle"
      role="dialog"
      aria-label="添加选中批注"
      @keydown="onComposeKeydown"
    >
      <p class="selection-bubble-quote">“{{ selection.quote }}”</p>
      <textarea
        ref="inputRef"
        v-model="body"
        rows="2"
        maxlength="2000"
        class="selection-bubble-input"
        aria-label="写下评论"
        placeholder="写下评论…"
        :disabled="busy"
      />
      <p v-if="error" class="selection-bubble-error" role="alert">{{ error }}</p>
      <div class="selection-bubble-actions">
        <button type="button" class="selection-bubble-cancel" :disabled="busy" @click="emit('cancel')">取消</button>
        <button
          type="button"
          class="selection-bubble-submit"
          :disabled="!canSubmit"
          @click="handleSubmit"
        >{{ busy ? '发送中…' : '添加评论' }}</button>
      </div>
    </div>
  </Teleport>
</template>

<style scoped>
.selection-comment-pill,
.selection-comment-bubble {
  position: fixed;
  z-index: 2100;
  border: 1px solid rgba(255, 255, 255, 0.14);
  background: #1b2026;
  color: #f1f5f9;
  box-shadow: 0 12px 30px rgba(7, 12, 18, 0.36);
}
.selection-comment-pill {
  border-radius: 999px;
  padding: 3px;
}
.selection-pill-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 30px;
  padding: 0 11px 0 9px;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: #f1f5f9;
  font-size: 12.5px;
  font-weight: 550;
  cursor: pointer;
}
.selection-pill-btn:hover {
  background: rgba(255, 255, 255, 0.1);
}
.selection-pill-btn:focus-visible {
  outline: 2px solid #ffffff;
  outline-offset: 2px;
}
.selection-pill-btn svg {
  width: 14px;
  height: 14px;
  stroke: currentColor;
  stroke-width: 1.9;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.selection-pill-key {
  font-family: inherit;
  font-size: 11px;
  font-weight: 600;
  color: #9aa6b4;
}

.selection-comment-bubble {
  width: min(340px, calc(100vw - 20px));
  border-radius: 12px;
  padding: 10px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.selection-bubble-quote {
  margin: 0;
  padding-left: 8px;
  border-left: 2px solid #e59e1b;
  font-size: 11.5px;
  color: #aeb9c6;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.selection-bubble-input {
  width: 100%;
  box-sizing: border-box;
  resize: vertical;
  min-height: 54px;
  border: 1px solid rgba(255, 255, 255, 0.14);
  border-radius: 8px;
  padding: 8px 10px;
  background: #252b33;
  color: #f3f6fa;
  font: inherit;
  font-size: 13px;
  line-height: 1.5;
}
.selection-bubble-input::placeholder {
  color: #8b96a4;
}
.selection-bubble-input:focus {
  outline: 2px solid #ffffff;
  outline-offset: 2px;
}
.selection-bubble-error {
  margin: 0;
  font-size: 12px;
  color: #ff8b82;
}
.selection-bubble-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.selection-bubble-cancel {
  border: 0;
  background: transparent;
  padding: 5px 8px;
  border-radius: 6px;
  color: #aeb9c6;
  font-size: 12.5px;
  cursor: pointer;
}
.selection-bubble-cancel:hover:not(:disabled) {
  color: #ffffff;
  background: rgba(255, 255, 255, 0.08);
}
.selection-bubble-submit {
  border: 0;
  border-radius: 999px;
  padding: 6px 14px;
  background: var(--accent, #0b6b5f);
  color: #ffffff;
  font-size: 12.5px;
  font-weight: 600;
  cursor: pointer;
}
.selection-bubble-submit:hover:not(:disabled) {
  background: var(--accent-hover, #07554b);
}
.selection-bubble-submit:disabled,
.selection-bubble-cancel:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
</style>
