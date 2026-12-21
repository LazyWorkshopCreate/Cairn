<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import {
  normalizeTagInput,
  normalizeTagKey,
  readTaskTags,
  type TagSuggestion,
} from './tasksApi'

const props = withDefaults(
  defineProps<{
    modelValue: string[]
    scope: string
    disabled?: boolean
    maxTags?: number
  }>(),
  {
    disabled: false,
    maxTags: 10,
  },
)

const emit = defineEmits<{
  'update:modelValue': [tags: string[]]
}>()

const compact = computed(() => layoutState.level === 'compact')
const root = ref<HTMLElement>()
const inputRef = ref<HTMLInputElement>()
const draft = ref('')
const open = ref(false)
const loading = ref(false)
const error = ref('')
const suggestions = ref<TagSuggestion[]>([])
let reqSeq = 0

const selectedKeys = computed(() => new Set(props.modelValue.map(normalizeTagKey)))
const filteredSuggestions = computed(() =>
  suggestions.value.filter(item => !selectedKeys.value.has(normalizeTagKey(item.tag))),
)

async function fetchSuggestions() {
  if (!props.scope) return
  const seq = ++reqSeq
  loading.value = true
  try {
    const items = await readTaskTags(props.scope, {
      q: draft.value.trim() || undefined,
      includeDescendants: true,
      limit: 30,
    })
    if (seq !== reqSeq) return
    suggestions.value = items
  } catch {
    if (seq === reqSeq) suggestions.value = []
  } finally {
    if (seq === reqSeq) loading.value = false
  }
}

watch(draft, (_, __, onCleanup) => {
  if (!open.value) return
  const id = setTimeout(() => {
    void fetchSuggestions()
  }, 160)
  onCleanup(() => clearTimeout(id))
})

watch(() => props.scope, () => {
  suggestions.value = []
})

function onFocus() {
  if (props.disabled) return
  open.value = true
  void fetchSuggestions()
}

function addTag(raw: string): boolean {
  error.value = ''
  if (/[\r\n,\u0000-\u001f\u007f]/.test(raw)) {
    error.value = '标签不能包含逗号、换行或控制字符。'
    return false
  }
  const clean = normalizeTagInput(raw)
  const key = normalizeTagKey(clean)
  if (!clean || !key) return false
  if (Array.from(clean).length > 32 || Array.from(key).length > 32) {
    error.value = '单个标签长度不能超过 32 个字符。'
    return false
  }
  if (selectedKeys.value.has(key)) {
    draft.value = ''
    return true
  }
  if (props.modelValue.length >= props.maxTags) {
    error.value = `最多添加 ${props.maxTags} 个标签。`
    return false
  }
  emit('update:modelValue', [...props.modelValue, clean])
  draft.value = ''
  return true
}

function removeTag(index: number) {
  if (props.disabled) return
  error.value = ''
  emit(
    'update:modelValue',
    props.modelValue.filter((_, idx) => idx !== index),
  )
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Enter' || event.key === ',') {
    event.preventDefault()
    if (draft.value.trim()) addTag(draft.value)
  } else if (event.key === 'Backspace' && !draft.value && props.modelValue.length) {
    removeTag(props.modelValue.length - 1)
  } else if (event.key === 'Escape' && open.value) {
    open.value = false
    event.stopPropagation()
  }
}

function onDocumentClick(event: MouseEvent) {
  if (!open.value || !root.value) return
  const target = event.target as Node | null
  if (target && !root.value.contains(target)) open.value = false
}

onMounted(() => {
  document.addEventListener('click', onDocumentClick)
})

onUnmounted(() => {
  document.removeEventListener('click', onDocumentClick)
})
</script>

<template>
  <div ref="root" class="tag-input-root" :class="{ 'is-compact': compact }">
    <div
      class="tag-input-box"
      :class="{ disabled }"
      @click="inputRef?.focus()"
    >
      <span v-for="(tag, idx) in modelValue" :key="tag + '-' + idx" class="tag-chip">
        <span># {{ tag }}</span>
        <button
          v-if="!disabled"
          type="button"
          class="tag-remove"
          :aria-label="'移除标签 ' + tag"
          @click.stop="removeTag(idx)"
        >
          ×
        </button>
      </span>

      <input
        ref="inputRef"
        v-model="draft"
        type="text"
        class="tag-text-input"
        :disabled="disabled"
        :placeholder="modelValue.length ? '继续输入标签…' : '输入或选择标签…'"
        aria-label="任务标签"
        @focus="onFocus"
        @keydown="onKeydown"
      />
    </div>

    <p v-if="error" class="tag-error" role="alert">{{ error }}</p>

    <div v-if="open && !disabled && (loading || filteredSuggestions.length || draft.trim())" class="tag-dropdown" role="listbox" aria-label="常用标签建议">
      <p v-if="loading" class="tag-drop-empty">正在加载常用标签…</p>
      <template v-else>
        <button
          v-for="item in filteredSuggestions"
          :key="item.tag"
          type="button"
          class="tag-drop-item"
          @mousedown.prevent="addTag(item.tag)"
        >
          <span># {{ item.tag }}</span>
          <small>{{ item.count }}</small>
        </button>
        <button
          v-if="draft.trim() && !selectedKeys.has(normalizeTagKey(draft)) && !filteredSuggestions.some(s => normalizeTagKey(s.tag) === normalizeTagKey(draft))"
          type="button"
          class="tag-drop-item is-create"
          @mousedown.prevent="addTag(draft)"
        >
          <span>添加标签 # {{ normalizeTagInput(draft) }}</span>
        </button>
      </template>
    </div>
  </div>
</template>

<style scoped>
.tag-input-root {
  position: relative;
  min-width: 0;
  width: 100%;
}

.tag-input-box {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px;
  min-height: var(--ctrl-h, var(--control-height));
  padding: 4px 8px;
  border: 1px solid var(--control-edge);
  border-radius: var(--control-radius);
  background: var(--surface);
  cursor: text;
}

.tag-input-box:focus-within {
  border-color: var(--accent);
  outline: 2px solid var(--control-focus);
  outline-offset: 2px;
}

.tag-input-box.disabled {
  background: #f4f5f6;
  cursor: not-allowed;
}

.tag-chip {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  padding: 1px 6px;
  border-radius: 5px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11.5px;
  font-weight: 550;
  line-height: 1.5;
}

.tag-remove {
  border: 0;
  background: transparent;
  color: #2f5fb3;
  padding: 0 2px;
  min-height: 18px;
  line-height: 1;
  font-size: 13px;
}

.tag-remove:hover {
  color: var(--danger);
}

.tag-text-input {
  flex: 1 1 90px;
  min-width: 72px;
  min-height: 24px !important;
  border: 0 !important;
  padding: 0 2px !important;
  background: transparent !important;
  font-size: var(--ctrl-font, 12.5px);
}

.tag-text-input:focus-visible {
  outline: none;
}

.tag-error {
  margin: 4px 0 0;
  color: var(--danger);
  font-size: 11.5px;
}

.tag-dropdown {
  position: absolute;
  top: calc(100% + 4px);
  left: 0;
  right: 0;
  z-index: 45;
  max-height: 200px;
  overflow-y: auto;
  padding: 4px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop);
  display: grid;
  gap: 2px;
}

.tag-drop-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  width: 100%;
  min-height: 28px;
  padding: 4px 8px;
  border: 0;
  border-radius: 5px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  text-align: left;
}

.tag-drop-item:hover {
  background: var(--accent-soft);
  color: var(--accent);
}

.tag-drop-item.is-create {
  color: var(--accent);
  font-weight: 600;
}

.tag-drop-item small {
  color: var(--muted);
  font-size: 11px;
  font-variant-numeric: tabular-nums;
}

.tag-drop-empty {
  margin: 0;
  padding: 8px;
  color: var(--muted);
  font-size: 12px;
}

.tag-input-root.is-compact .tag-input-box {
  min-height: var(--tap-min, 44px);
  padding: 4px 8px;
  gap: 6px;
}

.tag-input-root.is-compact .tag-chip {
  min-height: var(--tap-min, 44px);
  padding: 0 4px 0 10px;
  font-size: 14px;
}

.tag-input-root.is-compact .tag-remove {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
  padding: 0;
  font-size: 18px;
}

.tag-input-root.is-compact .tag-text-input {
  min-height: var(--tap-min, 44px) !important;
  font-size: var(--mobile-font-body, 16px);
}

.tag-input-root.is-compact .tag-drop-item {
  min-height: var(--tap-min, 44px);
  padding: 8px 10px;
  font-size: 14px;
}
</style>
