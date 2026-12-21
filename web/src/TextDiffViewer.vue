<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import type { MergeView } from '@codemirror/merge'
import type { EditorView } from '@codemirror/view'
import { useFullscreen } from './fullscreen'

const props = withDefaults(
  defineProps<{
    baseText: string
    targetText: string
    language?: 'markdown' | 'html' | 'plain'
    theme?: 'light' | 'dark'
    compact?: boolean
    initialMode?: 'split' | 'unified'
    baseLabel?: string
    targetLabel?: string
    initialCollapseUnchanged?: boolean
  }>(),
  {
    language: 'markdown',
    theme: 'light',
    compact: false,
    initialMode: 'split',
    baseLabel: '基准版本',
    targetLabel: '对比版本',
    initialCollapseUnchanged: true,
  },
)

const host = ref<HTMLElement | null>(null)
const selectedMode = ref<'split' | 'unified'>(props.initialMode)
const collapseUnchanged = ref(props.initialCollapseUnchanged)
const loadError = ref('')
const loading = ref(true)
const chunkCount = ref(0)
const activeChunkIndex = ref(-1)
const { isFullscreen, toggleFullscreen } = useFullscreen()

const mergeInstance = shallowRef<MergeView | null>(null)
const unifiedInstance = shallowRef<EditorView | null>(null)
let mergeModule: typeof import('@codemirror/merge') | null = null

const effectiveMode = computed<'split' | 'unified'>(() =>
  props.compact ? 'unified' : selectedMode.value,
)

let renderSequence = 0

function destroyInstances(): void {
  mergeInstance.value?.destroy()
  mergeInstance.value = null
  unifiedInstance.value?.destroy()
  unifiedInstance.value = null
}

function getPrimaryEditor(): EditorView | null {
  return mergeInstance.value?.b ?? unifiedInstance.value ?? null
}

function syncChunkMeta(): void {
  const editor = getPrimaryEditor()
  if (!editor || !mergeModule) {
    chunkCount.value = 0
    activeChunkIndex.value = -1
    return
  }
  const info = mergeModule.getChunks(editor.state)
  const chunks = info?.chunks ?? mergeInstance.value?.chunks ?? []
  chunkCount.value = chunks.length
  if (!chunks.length) {
    activeChunkIndex.value = -1
    return
  }
  const cursor = editor.state.selection.main.head
  const found = chunks.findIndex(c => {
    const start = info?.side === 'a' ? c.fromA : c.fromB
    const end = info?.side === 'a' ? c.toA : c.toB
    return cursor >= start && cursor <= Math.max(start, end)
  })
  if (found >= 0) {
    activeChunkIndex.value = found
  } else if (activeChunkIndex.value >= chunks.length) {
    activeChunkIndex.value = 0
  }
}

function navigateChunk(direction: 'next' | 'prev'): void {
  const editor = getPrimaryEditor()
  if (!editor || !mergeModule || chunkCount.value === 0) return
  const ok = direction === 'next'
    ? mergeModule.goToNextChunk(editor)
    : mergeModule.goToPreviousChunk(editor)
  if (ok) {
    editor.focus()
    syncChunkMeta()
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (!event.altKey) return
  if (event.key === 'ArrowDown') {
    event.preventDefault()
    navigateChunk('next')
  } else if (event.key === 'ArrowUp') {
    event.preventDefault()
    navigateChunk('prev')
  }
}

async function mountDiff(): Promise<void> {
  const seq = ++renderSequence
  if (!host.value) return
  loading.value = true
  loadError.value = ''
  destroyInstances()

  try {
    const [cmCore, cmState, cmView, cmMerge, langMd, langHtml] = await Promise.all([
      import('codemirror'),
      import('@codemirror/state'),
      import('@codemirror/view'),
      import('@codemirror/merge'),
      import('@codemirror/lang-markdown'),
      import('@codemirror/lang-html'),
    ])
    if (seq !== renderSequence || !host.value) return
    mergeModule = cmMerge

    const languageExtensions = props.language === 'markdown'
      ? [langMd.markdown()]
      : props.language === 'html'
        ? [langHtml.html()]
        : []

    const themeExt = props.theme === 'dark'
      ? [cmView.EditorView.theme({
          '&': { backgroundColor: '#151c1a', color: '#e6efec' },
          '.cm-gutters': { backgroundColor: '#1c2623', color: '#8ca39c', borderRight: '1px solid #2b3834' },
        }, { dark: true })]
      : []

    const baseExtensions = [
      cmCore.basicSetup,
      ...languageExtensions,
      ...themeExt,
      cmView.EditorView.lineWrapping,
      cmState.EditorState.readOnly.of(true),
      cmView.EditorView.editable.of(false),
    ]

    const collapseConfig = collapseUnchanged.value ? { margin: 3, minSize: 4 } : undefined
    const diffConfig = { scanLimit: 500, timeout: 1000 }
    const label = (name: string) => cmView.EditorView.contentAttributes.of({ 'aria-label': name })

    if (effectiveMode.value === 'split') {
      mergeInstance.value = new cmMerge.MergeView({
        a: { doc: props.baseText, extensions: [...baseExtensions, label(`基准 · ${props.baseLabel}`)] },
        b: { doc: props.targetText, extensions: [...baseExtensions, label(`目标 · ${props.targetLabel}`)] },
        collapseUnchanged: collapseConfig,
        diffConfig,
        gutter: true,
        highlightChanges: true,
        parent: host.value,
      })
      chunkCount.value = mergeInstance.value.chunks.length
      activeChunkIndex.value = mergeInstance.value.chunks.length ? 0 : -1
    } else {
      const editor = new cmView.EditorView({
        state: cmState.EditorState.create({
          doc: props.targetText,
          extensions: [
            ...baseExtensions,
            label(`差异 · ${props.baseLabel} 与 ${props.targetLabel}`),
            cmMerge.unifiedMergeView({
              original: props.baseText,
              highlightChanges: true,
              gutter: true,
              mergeControls: false,
              collapseUnchanged: collapseConfig,
              diffConfig,
            }),
          ],
        }),
        parent: host.value,
      })
      unifiedInstance.value = editor
      syncChunkMeta()
    }
  } catch (cause) {
    if (seq === renderSequence) {
      loadError.value = cause instanceof Error ? cause.message : '差异组件加载失败。'
    }
  } finally {
    if (seq === renderSequence) loading.value = false
  }
}

onMounted(() => { void mountDiff() })
watch(
  () => [props.baseText, props.targetText, props.baseLabel, props.targetLabel,
    props.language, props.theme, effectiveMode.value, collapseUnchanged.value],
  () => { void mountDiff() },
)
onBeforeUnmount(() => {
  renderSequence++
  destroyInstances()
})
</script>

<template>
  <div class="text-diff-viewer" :class="{ 'is-dark': theme === 'dark', 'is-fullscreen': isFullscreen }" @keydown="onKeydown">
    <div class="diff-toolbar" role="toolbar" aria-label="文本差异控制">
      <div class="diff-side-labels">
        <span class="diff-side-badge diff-side-a">基准：{{ baseLabel }}</span>
        <span aria-hidden="true">→</span>
        <span class="diff-side-badge diff-side-b">目标：{{ targetLabel }}</span>
      </div>
      <div class="diff-toolbar-controls">
        <div v-if="!compact" class="diff-mode-toggle" role="group" aria-label="对比视图模式">
          <button
            type="button"
            class="diff-icon-btn"
            :class="{ active: effectiveMode === 'split' }"
            :aria-pressed="effectiveMode === 'split'"
            aria-label="并排"
            title="并排对比"
            @click="selectedMode = 'split'"
          >
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2" /><path d="M12 4v16" /></svg>
          </button>
          <button
            type="button"
            class="diff-icon-btn"
            :class="{ active: effectiveMode === 'unified' }"
            :aria-pressed="effectiveMode === 'unified'"
            aria-label="行内"
            title="行内对比"
            @click="selectedMode = 'unified'"
          >
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2" /><path d="M7 9h10M7 13h10M7 17h6" /></svg>
          </button>
        </div>
        <button
          type="button"
          class="diff-icon-btn"
          :class="{ active: collapseUnchanged }"
          :aria-pressed="collapseUnchanged"
          aria-label="折叠相同上下文"
          :title="collapseUnchanged ? '展开全文上下文' : '折叠未改动上下文'"
          @click="collapseUnchanged = !collapseUnchanged"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true">
            <path v-if="collapseUnchanged" d="m8 4 4 4 4-4M8 20l4-4 4 4M4 12h16" />
            <path v-else d="m8 8 4-4 4 4M8 16l4 4 4-4M4 12h16" />
          </svg>
        </button>
        <div class="diff-chunk-nav" role="group" aria-label="差异块导航">
          <button
            type="button"
            class="diff-icon-btn"
            :disabled="chunkCount === 0"
            aria-label="上一处差异"
            title="上一处差异 (Alt+↑)"
            @click="navigateChunk('prev')"
          >
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m18 15-6-6-6 6" /></svg>
          </button>
          <span class="diff-chunk-count" aria-live="polite">
            <template v-if="chunkCount > 0">
              {{ activeChunkIndex >= 0 ? activeChunkIndex + 1 : 1 }} / {{ chunkCount }}
            </template>
            <template v-else>0 / 0</template>
          </span>
          <button
            type="button"
            class="diff-icon-btn"
            :disabled="chunkCount === 0"
            aria-label="下一处差异"
            title="下一处差异 (Alt+↓)"
            @click="navigateChunk('next')"
          >
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m6 9 6 6 6-6" /></svg>
          </button>
        </div>
        <button
          type="button"
          class="diff-icon-btn"
          :class="{ active: isFullscreen }"
          :aria-pressed="isFullscreen"
          :aria-label="isFullscreen ? '退出全屏' : '全屏查看'"
          :title="isFullscreen ? '退出全屏' : '全屏查看'"
          @click="toggleFullscreen"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true">
            <path v-if="!isFullscreen" d="M4 9V4h5m6 0h5v5M4 15v5h5m6 0h5v-5" />
            <path v-else d="M9 4v5H4m16 0h-5V4M4 15h5v5m6 0v-5h5" />
          </svg>
        </button>
      </div>
    </div>

    <div v-if="loadError" class="status-banner error" role="alert">{{ loadError }}</div>
    <div v-show="loading" class="diff-loading" role="status">正在渲染差异视图…</div>
    <div ref="host" class="diff-editor-host" />
  </div>
</template>

<style scoped>
.text-diff-viewer {
  display: flex;
  flex-direction: column;
  min-height: 260px;
  height: 100%;
  border: 1px solid var(--line, #d9e2df);
  border-radius: 8px;
  overflow: hidden;
  background: #fff;
}
.text-diff-viewer.is-fullscreen {
  position: fixed;
  inset: 0;
  z-index: 2200;
  width: 100vw;
  height: 100dvh;
  border: 0;
  border-radius: 0;
}
.text-diff-viewer.is-dark {
  background: #151c1a;
  color: #e6efec;
}
.diff-toolbar {
  flex: none;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 10px;
  border-bottom: 1px solid var(--line, #d9e2df);
  background: #f6f9f8;
}
.text-diff-viewer.is-dark .diff-toolbar {
  background: #1c2623;
  border-bottom-color: #2b3834;
}
.diff-side-labels {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  font-size: 12px;
  color: #384a45;
}
.text-diff-viewer.is-dark .diff-side-labels { color: #b8c9c4; }
.diff-side-badge {
  padding: 2px 8px;
  border-radius: 999px;
  font-weight: 600;
}
.diff-side-a { background: #fcebeb; color: #8a1f1f; }
.diff-side-b { background: #e8f5ee; color: #165e3b; }
.diff-toolbar-controls {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
}
.diff-mode-toggle,
.diff-chunk-nav {
  display: inline-flex;
  align-items: center;
  gap: 2px;
}
.diff-icon-btn {
  display: grid;
  flex: none;
  place-items: center;
  width: 26px;
  height: 26px;
  padding: 4px;
  border: 1px solid transparent;
  border-radius: var(--control-radius, 6px);
  background: transparent;
  color: #536a61;
  cursor: pointer;
}
.diff-icon-btn:hover:not(:disabled),
.diff-icon-btn.active {
  background: #eaf3ee;
  color: var(--accent, #0b6b5f);
}
.text-diff-viewer.is-dark .diff-icon-btn { color: #b8c9c4; }
.text-diff-viewer.is-dark .diff-icon-btn:hover:not(:disabled),
.text-diff-viewer.is-dark .diff-icon-btn.active {
  background: #273732;
  color: #79d2bd;
}
.diff-icon-btn:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; }
.diff-icon-btn:disabled { opacity: 0.4; cursor: default; }
.diff-icon-btn svg {
  width: 15px;
  height: 15px;
  stroke: currentColor;
  stroke-width: 1.8;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.diff-chunk-count {
  min-width: 36px;
  text-align: center;
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  color: #5b716b;
}
.text-diff-viewer.is-dark .diff-chunk-count { color: #9db2ac; }
.diff-loading {
  padding: 12px;
  font-size: 13px;
  color: #5b716b;
}
.diff-editor-host {
  flex: 1 1 auto;
  min-height: 220px;
  overflow: auto;
}
.diff-editor-host :deep(.cm-mergeView),
.diff-editor-host :deep(.cm-editor) {
  height: 100%;
  font-size: 13px;
}
.diff-editor-host :deep(.cm-mergeViewEditors) {
  align-items: stretch;
}
@media (max-width: 760px) {
  .diff-icon-btn { width: var(--ctrl-btn-icon, 44px); height: var(--ctrl-btn-icon, 44px); }
}
[data-layout="compact"] .diff-icon-btn {
  width: var(--ctrl-btn-icon, 44px);
  height: var(--ctrl-btn-icon, 44px);
}
</style>
