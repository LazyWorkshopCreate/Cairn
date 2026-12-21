<script lang="ts">
const openSheetStack: symbol[] = []
let scrollLockCount = 0
let savedBodyOverflow = ''

function lockSheetBackground() {
  if (scrollLockCount++ === 0) {
    savedBodyOverflow = document.body.style.overflow
    document.body.style.overflow = 'hidden'
  }
}

function unlockSheetBackground() {
  if (scrollLockCount > 0 && --scrollLockCount === 0) {
    document.body.style.overflow = savedBodyOverflow
  }
}
</script>

<script setup lang="ts">
import { nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { hasVisibleMessageBox } from '../fullscreen'

const props = withDefaults(defineProps<{
  open: boolean
  title: string
  description?: string
  snap?: 'auto' | 'half' | 'full'
  expandable?: boolean
  zIndex?: number
  teleport?: boolean
}>(), {
  snap: 'auto',
  expandable: false,
  teleport: true,
})
const emit = defineEmits<{
  close: []
  'update:snap': [value: 'auto' | 'half' | 'full']
}>()
const panel = ref<HTMLElement | null>(null)
const currentSnap = ref<'auto' | 'half' | 'full'>(props.snap)
const sheetId = Symbol('bottom-sheet')
let previousFocus: HTMLElement | null = null
let locked = false

function close() { emit('close') }

function toggleExpand() {
  const collapsedSnap: 'auto' | 'half' = props.snap === 'auto' ? 'auto' : 'half'
  const next: 'auto' | 'half' | 'full' = currentSnap.value === 'full' ? collapsedSnap : 'full'
  currentSnap.value = next
  emit('update:snap', next)
}

function focusableElements(): HTMLElement[] {
  if (!panel.value) return []
  return Array.from(panel.value.querySelectorAll<HTMLElement>(
    'button:not(:disabled), a[href], input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])'
  )).filter(el => el.offsetParent !== null || el === document.activeElement)
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') {
    if (event.isComposing || event.defaultPrevented) return
    if (openSheetStack[openSheetStack.length - 1] !== sheetId || hasVisibleMessageBox()) return
    event.preventDefault()
    event.stopPropagation()
    close()
    return
  }
  if (event.key !== 'Tab') return
  const items = focusableElements()
  if (!items.length) return
  const first = items[0]
  const last = items[items.length - 1]
  const active = document.activeElement
  if (!panel.value?.contains(active)) {
    event.preventDefault()
    first.focus()
    return
  }
  if (event.shiftKey && active === first) {
    event.preventDefault()
    last.focus()
  } else if (!event.shiftKey && active === last) {
    event.preventDefault()
    first.focus()
  }
}

async function focusFirst() {
  await nextTick()
  focusableElements()[0]?.focus()
}

function lockBackground() {
  if (locked) return
  locked = true
  openSheetStack.push(sheetId)
  lockSheetBackground()
}

function unlockBackground() {
  const index = openSheetStack.lastIndexOf(sheetId)
  if (index >= 0) openSheetStack.splice(index, 1)
  if (!locked) return
  locked = false
  unlockSheetBackground()
}

watch(() => props.snap, next => {
  currentSnap.value = next
})

watch(() => props.open, async (open, prevOpen) => {
  if (open) {
    currentSnap.value = props.snap
    previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    document.addEventListener('keydown', onKeydown)
    lockBackground()
    await focusFirst()
  } else if (prevOpen) {
    document.removeEventListener('keydown', onKeydown)
    unlockBackground()
    if (previousFocus?.isConnected) previousFocus.focus()
    previousFocus = null
  }
}, { immediate: true })

onBeforeUnmount(() => {
  document.removeEventListener('keydown', onKeydown)
  if (props.open) {
    unlockBackground()
    if (previousFocus?.isConnected) previousFocus.focus()
    previousFocus = null
  }
})
</script>

<template>
  <Teleport to="body" :disabled="!teleport">
    <div v-if="open" class="mobile-sheet-layer" :style="zIndex ? { zIndex: String(zIndex) } : undefined">
      <div class="mobile-sheet-backdrop" @click="close"></div>
      <section
        ref="panel"
        :class="['mobile-sheet', `is-${currentSnap}`]"
        :data-snap="currentSnap"
        role="dialog"
        aria-modal="true"
        :aria-label="title"
        @keydown.esc="onKeydown"
      >
        <div v-if="currentSnap !== 'full'" class="mobile-sheet-handle" aria-hidden="true"></div>
        <header class="mobile-sheet-head">
          <h2 class="mobile-sheet-title">{{ title }}</h2>
          <div class="mobile-sheet-head-actions">
            <slot name="header-actions" />
            <button
              v-if="expandable"
              type="button"
              class="mobile-sheet-expand"
              :aria-label="currentSnap === 'full' ? '恢复半屏' : '展开全屏'"
              :aria-pressed="currentSnap === 'full'"
              @click="toggleExpand"
            >
              <svg v-if="currentSnap === 'full'" viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M9 4v5H4M15 20v-5h5M15 4v5h5M9 20v-5H4"/></svg>
              <svg v-else viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 9V4h5M20 15v5h-5M15 4h5v5M9 20H4v-5"/></svg>
            </button>
            <button type="button" class="mobile-sheet-close" aria-label="关闭" @click="close">
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M6 6l12 12M18 6 6 18"/></svg>
            </button>
          </div>
        </header>
        <p v-if="description" class="mobile-sheet-desc">{{ description }}</p>
        <div class="mobile-sheet-body"><slot /></div>
        <footer v-if="$slots.footer" class="mobile-sheet-footer"><slot name="footer" /></footer>
      </section>
    </div>
  </Teleport>
</template>

<style scoped>
.mobile-sheet-layer { position: fixed; inset: 0; z-index: 120; display: flex; flex-direction: column; justify-content: flex-end; }
.mobile-sheet-backdrop { position: absolute; inset: 0; background: rgba(16, 24, 40, .42); }
.mobile-sheet {
  position: relative;
  max-height: calc(var(--app-height, 100dvh) - var(--safe-top) - 12px);
  display: flex;
  flex-direction: column;
  padding: 8px max(16px, var(--safe-right)) calc(14px + var(--safe-bottom)) max(16px, var(--safe-left));
  border-radius: 16px 16px 0 0;
  background: #fff;
  box-shadow: 0 -12px 40px rgba(16, 24, 40, .18);
  transition: height .2s ease, max-height .2s ease;
}
.mobile-sheet.is-half {
  height: calc(var(--app-height, 100dvh) * 0.54);
  max-height: calc(var(--app-height, 100dvh) - var(--safe-top) - 12px);
}
.mobile-sheet.is-full {
  height: var(--app-height, 100dvh);
  max-height: var(--app-height, 100dvh);
  border-radius: 0;
  padding-top: calc(8px + var(--safe-top));
}
.mobile-sheet-handle {
  width: 36px;
  height: 4px;
  border-radius: 999px;
  background: var(--line-strong, #d5dade);
  margin: 0 auto 6px;
  flex: none;
}
html:not([data-layout="compact"]) .mobile-sheet-layer { align-items: center; justify-content: center; }
html:not([data-layout="compact"]) .mobile-sheet {
  width: min(480px, 92vw); max-height: 84dvh; border-radius: 12px; padding: 12px 20px 18px;
}
html:not([data-layout="compact"]) .mobile-sheet-handle { display: none; }
.mobile-sheet-head { display: flex; align-items: center; gap: 8px; min-height: var(--tap-min); flex: none; }
.mobile-sheet-head-actions { display: inline-flex; align-items: center; gap: 2px; flex: none; }
.mobile-sheet-title { flex: 1; min-width: 0; margin: 0; color: var(--ink, #1d2c29); font-size: 16px; font-weight: 700; overflow-wrap: anywhere; }
.mobile-sheet-expand,
.mobile-sheet-close {
  display: grid;
  place-items: center;
  flex: none;
  width: var(--tap-min);
  height: var(--tap-min);
  padding: 0;
  border: 0;
  border-radius: var(--control-radius);
  background: transparent;
  color: var(--muted);
}
.mobile-sheet-close { margin-right: -8px; }
.mobile-sheet-expand:hover,
.mobile-sheet-close:hover { background: var(--accent-soft); }
.mobile-sheet-expand svg,
.mobile-sheet-close svg { width: 20px; height: 20px; stroke: currentColor; stroke-width: 2; stroke-linecap: round; stroke-linejoin: round; }
.mobile-sheet-desc { margin: 0 0 6px; color: var(--muted); font-size: 13px; line-height: 1.5; overflow-wrap: anywhere; flex: none; }
.mobile-sheet-body { flex: 1; min-height: 0; overflow-y: auto; padding-bottom: 4px; }
.mobile-sheet-footer {
  flex: none;
  display: flex;
  align-items: center;
  gap: 10px;
  padding-top: 12px;
  margin-top: 8px;
  border-top: 1px solid var(--line, #e7e9ec);
  background: #fff;
}
</style>
