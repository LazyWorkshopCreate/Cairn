<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import UiIcon from '../shared/UiIcon.vue'
import type { BrowseMode } from './useKnowledgeBrowser'

const choices = [
  { id: 'tree', label: '文件树', icon: 'sidebar' },
  { id: 'summary', label: '摘要列表', icon: 'list' },
] as const
const props = defineProps<{ mode: BrowseMode; inline?: boolean }>()
const emit = defineEmits<{ choose: [mode: BrowseMode] }>()
const root = ref<HTMLElement>()
const button = ref<HTMLButtonElement>()
const open = ref(false)

function focus(index: number) {
  const options = root.value?.querySelectorAll<HTMLButtonElement>('[role=menuitemradio]')
  options?.[(index + choices.length) % choices.length]?.focus()
}
function show() {
  open.value = true
  void nextTick(() => focus(choices.findIndex(item => item.id === props.mode)))
}
function close(restore = false) {
  open.value = false
  if (restore) button.value?.focus()
}
function move(event: KeyboardEvent, index: number) {
  const step = { ArrowUp: index - 1, ArrowDown: index + 1, Home: 0, End: choices.length - 1 }[event.key]
  if (step === undefined) return
  event.stopPropagation()
  event.preventDefault()
  focus(step)
}
function dismiss(event: Event) {
  if (open.value && !root.value?.contains(event.target as Node)) close()
}
function escape(event: KeyboardEvent) {
  if (!open.value) return
  event.stopPropagation()
  event.preventDefault()
  close(true)
}
onMounted(() => {
  document.addEventListener('pointerdown', dismiss)
  document.addEventListener('focusin', dismiss)
})
onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', dismiss)
  document.removeEventListener('focusin', dismiss)
})
</script>

<template>
  <div ref="root" class="browse-mode" :class="{ 'inline-mode': inline }" @keydown.esc="escape">
    <button type="button" ref="button" :aria-expanded="open" aria-haspopup="menu"
      :aria-label="mode === 'tree' ? '浏览方式：文件树' : '浏览方式：摘要列表'" :title="mode === 'tree' ? '浏览方式 · 文件树' : '浏览方式 · 摘要列表'"
      @click.stop="open ? close(true) : show()" @keydown.down.prevent="show" @keydown.up.prevent="show">
      <UiIcon :name="mode === 'tree' ? 'sidebar' : 'list'" />
      <template v-if="inline">浏览方式<span>{{ mode === 'tree' ? '文件树' : '摘要列表' }}</span></template>
    </button>
    <div v-if="open" role="menu" aria-label="浏览方式">
      <button v-for="(choice, i) in choices" :key="choice.id" type="button" role="menuitemradio" tabindex="-1"
        :aria-checked="mode === choice.id" @keydown="move($event, i)"
        @click="close(true); emit('choose', choice.id)">
        <UiIcon :name="choice.icon" :size="16" />{{ choice.label }}
        <UiIcon v-if="mode === choice.id" name="check" :size="16" />
      </button>
    </div>
  </div>
</template>

<style scoped>
.browse-mode { position: relative; flex: none; }
.browse-mode button {
  display: flex; align-items: center; gap: 9px; border: 0; border-radius: 5px;
  background: transparent; color: var(--ink); font-size: 13px; min-height: 34px; padding: 5px 9px;
}
.browse-mode > button {
  min-height: var(--control-height-icon); width: var(--control-height-icon); padding: 0; justify-content: center;
  color: var(--muted);
}
.browse-mode [role="menu"] {
  position: absolute; z-index: 32; top: calc(100% + 4px); right: 0; width: 154px;
  background: var(--surface); border: 1px solid var(--line); padding: 5px;
  border-radius: 9px; box-shadow: var(--refined-shadow-pop);
}
.browse-mode [role="menuitemradio"] { width: 100%; }
.document-header .browse-mode [role="menu"] { right: 0; }
.browse-mode [aria-checked="true"] { font-weight: 600; color: var(--accent); }
.browse-mode button:hover, .browse-mode button[aria-expanded="true"] { color: var(--accent); background: var(--accent-soft); }
.browse-mode.inline-mode > button:hover span, .browse-mode.inline-mode > button[aria-expanded="true"] span { color: var(--ink-2); }
.browse-mode button > :last-child:not(:first-child) { margin-left: auto; }
.browse-mode.inline-mode > button { width: 100%; min-height: 36px; padding: 5px 9px; color: var(--ink); }
.inline-mode span { color: var(--muted); font-size: 12px; }
.browse-mode.inline-mode [role="menu"] { position: static; width: 100%; box-shadow: none; border: 0; background: var(--canvas); }
.is-compact .browse-mode button { min-height: 44px; min-width: 44px; }
[data-layout="compact"] .browse-mode button { min-height: 44px; min-width: 44px; }
@media (pointer: coarse) { .browse-mode button { min-height: 44px; min-width: 44px; } }
</style>
