<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { useFullscreen } from '../fullscreen'
import { layoutState } from '../mobile/layout'
import { createScrollSyncController, elementScrollRatio, setElementScrollRatio } from '../scrollSync'
import SourceEditor from '../SourceEditor.vue'
import TaskRichPreview from './TaskRichPreview.vue'
import type { RichTextFormat } from './tasksApi'

const props = withDefaults(
  defineProps<{
    modelValue: string
    format: RichTextFormat
    lockFormat?: 'markdown'
    contextLabel: string
    projectName?: string
    taskTitle?: string
    minHeight?: number
    fillHeight?: boolean
    disabled?: boolean
    defaultMode?: 'edit' | 'split' | 'preview'
  }>(),
  {
    projectName: '',
    taskTitle: '',
    minHeight: 280,
    fillHeight: false,
    disabled: false,
    defaultMode: 'split',
  },
)

const emit = defineEmits<{
  'update:modelValue': [value: string]
  'update:format': [format: RichTextFormat]
}>()

const compact = computed(() => layoutState.level === 'compact')
const mode = ref<'edit' | 'split' | 'preview'>(props.defaultMode)
const lineWrapping = ref(true)
const effectiveMode = computed<'edit' | 'split' | 'preview'>(() =>
  compact.value && mode.value === 'split' ? 'edit' : mode.value,
)

function toggleLineWrapping() {
  lineWrapping.value = !lineWrapping.value
}

const editorRef = ref<InstanceType<typeof SourceEditor> | null>(null)
const previewPaneRef = ref<HTMLElement | null>(null)
const fullscreenHost = ref<HTMLElement | null>(null)
const fullscreenTriggerRef = ref<HTMLButtonElement | null>(null)

const scrollSync = createScrollSyncController((target, ratio) => {
  if (target === 'preview') {
    return setElementScrollRatio(previewPaneRef.value, ratio)
  }
  return editorRef.value?.scrollToRatio(ratio) ?? false
})

function onEditorScroll(ratio: number) {
  if (effectiveMode.value !== 'split') return
  scrollSync.onScroll('source', ratio)
}

function onPreviewScroll() {
  if (effectiveMode.value !== 'split') return
  scrollSync.onScroll('preview', elementScrollRatio(previewPaneRef.value))
}

onBeforeUnmount(() => {
  scrollSync.dispose()
})

const { isFullscreen, exitFullscreen } = useFullscreen()
const teleportActive = computed(() => isFullscreen.value && Boolean(fullscreenHost.value))

const displayTaskTitle = computed(() => props.taskTitle?.trim() || '未命名任务')

function enterEditorFullscreen() {
  isFullscreen.value = true
}

function exitEditorFullscreen() {
  exitFullscreen()
}

watch(isFullscreen, async (active, wasActive) => {
  if (active) {
    await nextTick()
    if (effectiveMode.value !== 'preview') {
      editorRef.value?.focus()
    }
  } else if (wasActive) {
    fullscreenHost.value = null
    await nextTick()
    fullscreenTriggerRef.value?.focus()
  }
})

watch(effectiveMode, async (next, prev) => {
  if (next !== 'split') return
  await nextTick()
  if (prev === 'preview') {
    scrollSync.syncNow('preview', elementScrollRatio(previewPaneRef.value))
  } else if (prev === 'edit') {
    scrollSync.syncNow('source', editorRef.value?.getScrollRatio() ?? 0)
  }
})

function setFormat(next: RichTextFormat) {
  if (props.disabled || props.lockFormat || props.format === next) return
  emit('update:format', next)
}

function setMode(next: 'edit' | 'split' | 'preview') {
  mode.value = next
}

function runMarkdownAction(kind: 'h' | 'b' | 'i' | 'code' | 'list' | 'link' | 'math') {
  if (props.disabled) return
  const editor = editorRef.value
  if (!editor) return
  switch (kind) {
    case 'h':
      editor.insertLinePrefix('## ')
      break
    case 'b':
      editor.wrapSelection('**', '**', '加粗文本')
      break
    case 'i':
      editor.wrapSelection('*', '*', '斜体文本')
      break
    case 'code':
      editor.wrapSelection('`', '`', '代码')
      break
    case 'list':
      editor.insertLinePrefix('- ')
      break
    case 'link':
      editor.insertLink()
      break
    case 'math':
      editor.insertMath()
      break
  }
}

function runHtmlAction(kind: 'div' | 'table' | 'a' | 'code' | 'undo' | 'redo') {
  if (props.disabled) return
  const editor = editorRef.value
  if (!editor) return
  if (kind === 'undo') editor.undo()
  else if (kind === 'redo') editor.redo()
  else editor.insertHtmlTag(kind)
}

function setFullscreenHost(el: unknown) {
  fullscreenHost.value = el instanceof HTMLElement ? el : null
}

defineExpose({
  isFullscreen,
  enterFullscreen: enterEditorFullscreen,
  exitFullscreen: exitEditorFullscreen,
  focus: () => editorRef.value?.focus(),
  insertText: (text: string) => editorRef.value?.insertText(text) ?? false,
})
</script>

<template>
  <div class="task-rich-editor-root" :class="{ 'is-compact': compact, 'is-fill': fillHeight && !compact }">
    <div class="editor-inline-slot">
      <Teleport :to="fullscreenHost || 'body'" :disabled="!teleportActive">
        <div
          class="rich-editor-shell"
          :class="{ 'is-fullscreen': isFullscreen, 'is-disabled': disabled }"
          :style="!isFullscreen ? { '--editor-min-h': minHeight + 'px' } : undefined"
        >
          <div class="rich-toolbar" role="toolbar" :aria-label="contextLabel + '工具栏'">
            <div class="toolbar-left">
              <div v-if="!lockFormat" class="seg-group format-switch" role="group" aria-label="文本格式">
                <button
                  type="button"
                  class="seg-btn"
                  :aria-pressed="format === 'markdown'"
                  :disabled="disabled"
                  @click="setFormat('markdown')"
                >
                  Markdown
                </button>
                <button
                  type="button"
                  class="seg-btn"
                  :aria-pressed="format === 'html'"
                  :disabled="disabled"
                  @click="setFormat('html')"
                >
                  HTML
                </button>
              </div>

              <span v-if="!lockFormat" class="toolbar-sep" aria-hidden="true" />

              <div v-if="format === 'markdown'" class="format-actions" role="group" aria-label="Markdown 格式">
                <button type="button" class="fmt-btn" title="标题" aria-label="插入标题" :disabled="disabled" @click="runMarkdownAction('h')">H</button>
                <button type="button" class="fmt-btn" title="加粗" aria-label="加粗" :disabled="disabled" @click="runMarkdownAction('b')"><b>B</b></button>
                <button type="button" class="fmt-btn" title="斜体" aria-label="斜体" :disabled="disabled" @click="runMarkdownAction('i')"><i>I</i></button>
                <button type="button" class="fmt-btn" title="行内代码" aria-label="行内代码" :disabled="disabled" @click="runMarkdownAction('code')">&lt;/&gt;</button>
                <button type="button" class="fmt-btn" title="列表" aria-label="插入列表" :disabled="disabled" @click="runMarkdownAction('list')">列表</button>
                <button type="button" class="fmt-btn" title="链接" aria-label="插入链接" :disabled="disabled" @click="runMarkdownAction('link')">链接</button>
                <button type="button" class="fmt-btn" title="数学公式" aria-label="插入数学公式" :disabled="disabled" @click="runMarkdownAction('math')">公式</button>
              </div>

              <div v-else class="format-actions" role="group" aria-label="HTML 格式">
                <button type="button" class="fmt-btn" aria-label="插入 div 标签" :disabled="disabled" @click="runHtmlAction('div')">&lt;div&gt;</button>
                <button type="button" class="fmt-btn" aria-label="插入 table 标签" :disabled="disabled" @click="runHtmlAction('table')">&lt;table&gt;</button>
                <button type="button" class="fmt-btn" aria-label="插入 a 标签" :disabled="disabled" @click="runHtmlAction('a')">&lt;a&gt;</button>
                <button type="button" class="fmt-btn" aria-label="插入 code 标签" :disabled="disabled" @click="runHtmlAction('code')">&lt;code&gt;</button>
                <button type="button" class="fmt-btn" aria-label="撤销 HTML 编辑" :disabled="disabled" @click="runHtmlAction('undo')">撤销</button>
                <button type="button" class="fmt-btn" aria-label="重做 HTML 编辑" :disabled="disabled" @click="runHtmlAction('redo')">重做</button>
              </div>
            </div>

            <div class="toolbar-right">
              <div class="seg-group mode-switch" role="group" aria-label="编辑视图">
                <button
                  type="button"
                  class="seg-btn"
                  :aria-pressed="effectiveMode === 'edit'"
                  @click="setMode('edit')"
                >
                  编辑
                </button>
                <button
                  v-if="!compact"
                  type="button"
                  class="seg-btn"
                  :aria-pressed="effectiveMode === 'split'"
                  @click="setMode('split')"
                >
                  分栏
                </button>
                <button
                  type="button"
                  class="seg-btn"
                  :aria-pressed="effectiveMode === 'preview'"
                  @click="setMode('preview')"
                >
                  预览
                </button>
              </div>

              <button
                v-if="!compact && effectiveMode !== 'preview'"
                type="button"
                class="fmt-btn wrap-toggle-btn"
                :aria-pressed="lineWrapping"
                @click="toggleLineWrapping"
              >
                {{ lineWrapping ? '自动换行' : '横向滚动' }}
              </button>

              <button
                v-if="!isFullscreen"
                ref="fullscreenTriggerRef"
                type="button"
                class="fs-trigger-btn"
                @click="enterEditorFullscreen"
              >
                <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
                  <path
                    d="M2.5 6V3.5C2.5 2.95 2.95 2.5 3.5 2.5H6M10 2.5H12.5C13.05 2.5 13.5 2.95 13.5 3.5V6M13.5 10V12.5C13.5 13.05 13.05 13.5 12.5 13.5H10M6 13.5H3.5C2.95 13.5 2.5 13.05 2.5 12.5V10"
                    stroke="currentColor"
                    stroke-width="1.35"
                    stroke-linecap="round"
                  />
                </svg>
                <span>全屏</span>
              </button>
            </div>
          </div>

          <div class="rich-body" :class="'mode-' + effectiveMode">
            <div v-show="effectiveMode !== 'preview'" class="rich-source-pane">
              <SourceEditor
                ref="editorRef"
                :model-value="modelValue"
                :label="contextLabel"
                :language="format"
                :readonly="disabled"
                :line-wrapping="compact ? true : lineWrapping"
                :compact="compact"
                @update:model-value="emit('update:modelValue', $event)"
                @scroll="onEditorScroll"
              />
            </div>

            <div
              v-if="effectiveMode !== 'edit'"
              ref="previewPaneRef"
              class="rich-preview-pane"
              @scroll.passive="onPreviewScroll"
            >
              <TaskRichPreview
                :content="modelValue"
                :format="format"
                empty-text="暂无预览内容"
              />
            </div>
          </div>
        </div>
      </Teleport>
    </div>

    <ElDialog
      v-if="isFullscreen"
      :model-value="true"
      fullscreen
      append-to-body
      :show-close="false"
      :close-on-click-modal="false"
      :close-on-press-escape="false"
      class="task-rich-fullscreen-dialog"
      :aria-label="contextLabel + '全屏编辑'"
    >
      <div class="fullscreen-shell">
        <header class="fullscreen-topbar">
          <div class="fullscreen-context">
            <span v-if="projectName" class="context-project">{{ projectName }}</span>
            <strong class="context-field">{{ contextLabel }}</strong>
            <span class="context-sep" aria-hidden="true">/</span>
            <span class="context-title">{{ displayTaskTitle }}</span>
          </div>
          <div class="fullscreen-actions">
            <button type="button" class="secondary-button fs-bar-btn" @click="exitEditorFullscreen">
              退出全屏
            </button>
            <button type="button" class="primary-button fs-bar-btn" @click="exitEditorFullscreen">
              完成
            </button>
          </div>
        </header>

        <div :ref="setFullscreenHost" class="fullscreen-editor-slot" />
      </div>
    </ElDialog>
  </div>
</template>

<style scoped>
.task-rich-editor-root {
  min-width: 0;
  width: 100%;
}

.task-rich-editor-root.is-fill {
  flex: 1;
  min-height: 200px;
  height: 100%;
  display: flex;
  flex-direction: column;
}

.task-rich-editor-root.is-fill .editor-inline-slot {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.rich-editor-shell {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--control-border);
  border-radius: 8px;
  background: var(--surface);
  overflow: hidden;
  min-width: 0;
}

.task-rich-editor-root.is-fill .rich-editor-shell,
.rich-editor-shell.is-fullscreen {
  flex: 1;
  min-height: 0;
  height: 100%;
}

.rich-editor-shell.is-fullscreen {
  border: 0;
  border-radius: 0;
}

.rich-toolbar {
  flex: none;
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px 10px;
  padding: 6px 10px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
}

.toolbar-left,
.toolbar-right,
.format-actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
}

.toolbar-sep {
  width: 1px;
  height: 16px;
  margin: 0 4px;
  background: var(--line-strong);
}

.seg-group {
  display: inline-flex;
  align-items: center;
  padding: 2px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--canvas);
}

.seg-btn {
  min-height: 24px;
  padding: 0 9px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  white-space: nowrap;
}

.seg-btn[aria-pressed='true'] {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: 0 1px 2px rgba(16, 24, 40, 0.08);
}

.fmt-btn {
  min-height: 26px;
  padding: 0 7px;
  border: 1px solid transparent;
  border-radius: 5px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  white-space: nowrap;
}

.fmt-btn:hover:not(:disabled) {
  border-color: var(--line);
  background: var(--surface);
  color: var(--ink);
}

.fs-trigger-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 28px;
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: 6px;
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  white-space: nowrap;
}

.fs-trigger-btn svg {
  width: 13px;
  height: 13px;
}

.fs-trigger-btn:hover {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.wrap-toggle-btn[aria-pressed='true'] {
  border-color: #b6d3cf;
  background: var(--accent-soft);
  color: var(--accent);
}

.rich-body {
  display: grid;
  grid-template-rows: minmax(0, 1fr);
  height: clamp(220px, max(var(--editor-min-h, 280px), 36dvh), 440px);
  min-height: 0;
  overflow: hidden;
}

.task-rich-editor-root.is-fill .rich-body,
.rich-editor-shell.is-fullscreen .rich-body {
  flex: 1;
  min-height: 0;
  height: auto;
  max-height: none;
}

.rich-body.mode-split {
  grid-template-columns: minmax(0, 1fr) minmax(0, 1fr);
}

.rich-body.mode-edit,
.rich-body.mode-preview {
  grid-template-columns: minmax(0, 1fr);
}

.rich-source-pane {
  min-width: 0;
  min-height: 0;
  height: 100%;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.rich-body.mode-split .rich-source-pane {
  border-right: 1px solid var(--line);
}

.rich-source-pane :deep(.source-editor) {
  flex: 1;
  min-height: 0;
  height: 100%;
  overflow: hidden;
  display: flex;
  flex-direction: column;
}

.rich-source-pane :deep(.cm-editor) {
  flex: 1;
  min-height: 0;
  height: 100%;
  font-size: 13px;
}

.rich-source-pane :deep(.cm-scroller) {
  flex: 1;
  min-height: 0;
  overflow: auto !important;
}

.rich-source-pane :deep(.cm-focused) {
  outline: 2px solid var(--control-focus, #0b6b5f);
  outline-offset: -2px;
}

.rich-preview-pane {
  min-width: 0;
  min-height: 0;
  height: 100%;
  padding: 14px 16px;
  overflow: auto;
  scrollbar-gutter: stable;
  background: var(--surface);
}

.fullscreen-shell {
  display: flex;
  flex-direction: column;
  height: var(--app-height, 100dvh);
  background: var(--surface);
}

.fullscreen-topbar {
  flex: none;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: calc(10px + var(--safe-top, 0px)) max(16px, var(--safe-right, 0px)) 10px max(16px, var(--safe-left, 0px));
  border-bottom: 1px solid var(--line);
  background: var(--surface);
}

.fullscreen-context {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1;
}

.context-project {
  flex: none;
  padding: 2px 8px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
}

.context-field {
  flex: none;
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 650;
}

.context-sep {
  color: #b4bcc4;
  flex: none;
}

.context-title {
  min-width: 0;
  color: var(--ink-2);
  font-size: 13px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.fullscreen-actions {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: none;
}

.fs-bar-btn {
  min-height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12.5px);
}

.fullscreen-editor-slot {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  padding-bottom: var(--safe-bottom, 0px);
}

.task-rich-editor-root.is-compact .seg-btn,
.task-rich-editor-root.is-compact .fmt-btn,
.task-rich-editor-root.is-compact .fs-trigger-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>

<style>
.el-dialog.task-rich-fullscreen-dialog {
  padding: 0 !important;
  margin: 0 !important;
  border-radius: 0 !important;
  overflow: hidden;
}

.el-dialog.task-rich-fullscreen-dialog .el-dialog__header {
  display: none;
}

.el-dialog.task-rich-fullscreen-dialog .el-dialog__body {
  padding: 0 !important;
  height: var(--app-height, 100dvh);
  max-height: var(--app-height, 100dvh);
  overflow: hidden;
}
</style>
