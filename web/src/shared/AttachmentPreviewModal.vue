<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import TaskNewTabLink from '../tasks/TaskNewTabLink.vue'
import { formatFileSize } from '../tasks/tasksApi'
import AttachmentPreviewStage from './AttachmentPreviewStage.vue'
import type { PreviewAttachmentItem } from './attachmentPreview'

const props = defineProps<{
  visible: boolean
  items: PreviewAttachmentItem[]
  allItems?: PreviewAttachmentItem[]
  activeKey: string
  contextTitle?: string
}>()

const emit = defineEmits<{
  'update:visible': [visible: boolean]
  'update:activeKey': [key: string]
}>()

const scope = ref<'group' | 'all'>('group')
const currentKey = ref(props.activeKey)
const zoomPercent = ref(100)
const notice = ref('')
const tabsBox = ref<HTMLElement | null>(null)
const stage = ref<InstanceType<typeof AttachmentPreviewStage> | null>(null)
let lastFocus: HTMLElement | null = null

const displayed = computed<PreviewAttachmentItem[]>(() => {
  const all = props.allItems ?? []
  return scope.value === 'all' && all.length > props.items.length ? all : props.items
})

const activeItem = computed<PreviewAttachmentItem | null>(() =>
  displayed.value.find(item => item.key === currentKey.value) ?? displayed.value[0] ?? null,
)

const canShowAll = computed(() => (props.allItems?.length ?? 0) > props.items.length)

function syncKey(key: string) {
  currentKey.value = key
  emit('update:activeKey', key)
}

function keepActiveInScope() {
  if (displayed.value.some(item => item.key === currentKey.value)) return
  const first = displayed.value[0]
  if (first) syncKey(first.key)
}

function setScope(next: 'group' | 'all') {
  scope.value = next
  keepActiveInScope()
  void revealActiveTab()
}

function index() {
  return displayed.value.findIndex(item => item.key === activeItem.value?.key)
}

function step(delta: number) {
  if (displayed.value.length < 2) return
  const next = (index() + delta + displayed.value.length) % displayed.value.length
  syncKey(displayed.value[next]!.key)
  void revealActiveTab()
}

function select(key: string) {
  syncKey(key)
  void revealActiveTab()
}

async function revealActiveTab() {
  await nextTick()
  const active = tabsBox.value?.querySelector<HTMLElement>(`[data-key="${cssEscape(activeItem.value?.key ?? '')}"]`)
  active?.scrollIntoView({ inline: 'nearest', block: 'nearest' })
}

function cssEscape(value: string) {
  return value.replace(/["\\]/g, '\\$&')
}

function kindLabel(item: PreviewAttachmentItem): string {
  if (item.previewKind === 'image') return 'IMG'
  if (item.previewKind === 'media') return (item.contentType ?? '').startsWith('video/') ? 'VID' : 'AUD'
  if (item.previewKind === 'html_sandbox') return 'HTML'
  if (item.previewKind === 'text') return 'TXT'
  return 'FILE'
}

function onModel(value: boolean) {
  if (!value) close()
}

function close() {
  emit('update:visible', false)
}

function onDialogClosed() {
  // Do not steal focus if the dialog was reopened before its close transition completed.
  if (props.visible) return
  restoreFocusAfterDialog()
}

function restoreFocusAfterDialog() {
  const target = lastFocus
  lastFocus = null
  if (!target || !document.contains(target)) return
  target.focus()
}

function isEditableTarget(target: EventTarget | null): boolean {
  const element = target as HTMLElement | null
  if (!element) return false
  return element.isContentEditable
    || ['INPUT', 'TEXTAREA', 'SELECT'].includes(element.tagName)
}

function onKeydown(event: KeyboardEvent) {
  if (!props.visible) return
  if (event.ctrlKey || event.metaKey || event.altKey) return
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopImmediatePropagation()
    close()
    return
  }
  if (isEditableTarget(event.target)) return
  if (handleKeyCommand(event.key)) event.preventDefault()
}

function onKeyCommand(key: string) {
  if (!props.visible) return
  if (key === 'Escape') {
    close()
    return
  }
  handleKeyCommand(key)
}

function handleKeyCommand(key: string): boolean {
  if (key === 'ArrowLeft') step(-1)
  else if (key === 'ArrowRight') step(1)
  else if (key === '+' || key === '=') stage.value?.zoomIn()
  else if (key === '-') stage.value?.zoomOut()
  else if (key === '0') stage.value?.resetZoom()
  else return false
  return true
}

async function downloadActive() {
  const item = activeItem.value
  if (!item) return
  notice.value = ''
  try {
    await item.download()
  } catch (caught) {
    notice.value = caught instanceof Error ? caught.message : '下载失败，请稍后重试。'
  }
}

function onZoom(percent: number) {
  zoomPercent.value = percent
}

watch(() => props.activeKey, key => {
  if (key !== currentKey.value) currentKey.value = key
  void revealActiveTab()
})

watch(displayed, keepActiveInScope, { immediate: true })

watch(() => props.visible, visible => {
  if (visible) {
    if (!lastFocus) lastFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    scope.value = 'group'
    currentKey.value = props.activeKey
    zoomPercent.value = 100
    notice.value = ''
    keepActiveInScope()
    void revealActiveTab()
  }
}, { immediate: true })

onMounted(() => window.addEventListener('keydown', onKeydown, true))
onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown, true)
  if (lastFocus && document.contains(lastFocus)) {
    lastFocus.focus()
    lastFocus = null
  }
})
</script>

<template>
  <ElDialog
    :model-value="visible"
    class="attachment-preview-dialog"
    fullscreen
    append-to-body
    :close-on-press-escape="false"
    destroy-on-close
    :show-close="false"
    :title="contextTitle || '附件预览'"    @update:model-value="onModel"
    @closed="onDialogClosed"
  >
    <div class="apm">
      <header class="apm-bar">
        <div class="apm-bar-main">
          <div v-if="canShowAll" class="scope-switch" role="group" aria-label="附件范围">
            <button
              type="button"
              class="scope-btn"
              :class="{ active: scope === 'group' }"
              :aria-pressed="scope === 'group'"
              @click="setScope('group')"
            >本组 ({{ items.length }})</button>
            <button
              type="button"
              class="scope-btn"
              :class="{ active: scope === 'all' }"
              :aria-pressed="scope === 'all'"
              @click="setScope('all')"
            >全部 ({{ allItems?.length ?? 0 }})</button>
          </div>

          <div ref="tabsBox" class="tablist" role="tablist" aria-label="附件列表">
            <button
              v-for="item in displayed"
              :key="item.key"
              type="button"
              role="tab"
              class="tab"
              :class="{ active: item.key === activeItem?.key }"
              :aria-selected="item.key === activeItem?.key"
              :data-key="item.key"
              :title="item.fileName"
              @click="select(item.key)"
            >
              <span class="tab-kind" aria-hidden="true">{{ kindLabel(item) }}</span>
              <span class="tab-name">{{ item.fileName }}</span>
              <span v-if="scope === 'all' && item.groupLabel" class="tab-group">{{ item.groupLabel }}</span>
            </button>
          </div>
        </div>

        <div class="apm-bar-actions">
          <template v-if="displayed.length > 1">
            <button type="button" class="icon-control" aria-label="上一个附件" @click="step(-1)">‹</button>
            <span class="counter">{{ index() + 1 }} / {{ displayed.length }}</span>
            <button type="button" class="icon-control" aria-label="下一个附件" @click="step(1)">›</button>
          </template>

          <span v-if="activeItem" class="size-label">{{ formatFileSize(activeItem.sizeBytes) }}</span>

          <template v-if="activeItem?.previewKind === 'image'">
            <button type="button" class="icon-control" aria-label="缩小图片" @click="stage?.zoomOut()">−</button>
            <span class="zoom-label">{{ zoomPercent }}%</span>
            <button type="button" class="icon-control" aria-label="放大图片" @click="stage?.zoomIn()">+</button>
            <button type="button" class="text-control" @click="stage?.toggleActualSize()">1:1</button>
          </template>

          <button
            type="button"
            class="text-control"
            :disabled="!activeItem"
            @click="downloadActive"
          >下载</button>

          <TaskNewTabLink
            v-if="activeItem?.standalonePath"
            :path="activeItem.standalonePath"
            class="text-control newtab"
            title="在新标签页打开"
          >新标签页</TaskNewTabLink>

          <button type="button" class="icon-control close" aria-label="关闭预览" @click="close">×</button>
        </div>
      </header>

      <p v-if="notice" class="apm-notice" role="alert">{{ notice }}</p>

      <AttachmentPreviewStage
        v-if="visible && activeItem"
        ref="stage"
        :item="activeItem"
        @update:zoom="onZoom"
        @key-command="onKeyCommand"
      />
    </div>
  </ElDialog>
</template>

<style>
.attachment-preview-dialog {
  padding: 0;
}

.attachment-preview-dialog .el-dialog__header {
  display: none;
}

.attachment-preview-dialog .el-dialog__body {
  padding: 0;
  height: 100dvh;
  overflow: hidden;
}
</style>

<style scoped>
.apm {
  display: flex;
  flex-direction: column;
  height: 100dvh;
  max-height: 100dvh;
  min-height: 0;
  background: var(--canvas);
}

.apm-bar {
  display: flex;
  align-items: center;
  gap: 10px;
  flex: none;
  min-height: 48px;
  max-height: 54px;
  padding: 4px 10px;
  border-bottom: 1px solid var(--line);
  background: var(--surface);
}

.apm-bar-main {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  min-width: 0;
}

.scope-switch {
  display: inline-flex;
  flex: none;
  padding: 2px;
  border-radius: 999px;
  background: var(--sidebar);
}

.scope-btn {
  min-height: 28px;
  padding: 2px 10px;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}

.scope-btn.active {
  background: var(--surface);
  color: var(--ink);
  box-shadow: 0 1px 2px rgba(15, 35, 30, 0.12);
}

.tablist {
  display: flex;
  gap: 4px;
  min-width: 0;
  overflow-x: auto;
  scrollbar-width: thin;
}

.tab {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  flex: none;
  max-width: 240px;
  min-height: 32px;
  padding: 3px 9px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  text-align: left;
}

.tab.active {
  border-color: var(--control-border);
  background: var(--sidebar);
  color: var(--ink);
}

.tab-kind {
  flex: none;
  font-size: 9px;
  font-weight: 700;
  color: var(--muted);
}

.tab-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tab-group {
  flex: none;
  padding: 0 5px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 9.5px;
}

.apm-bar-actions {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  flex: none;
}

.icon-control,
.text-control {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-height: 28px;
  min-width: 28px;
  padding: 2px 7px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 600;
  text-decoration: none;
}

.icon-control:hover,
.text-control:hover:not(:disabled) {
  background: var(--sidebar);
}

.icon-control.close {
  font-size: 16px;
  line-height: 1;
}

.counter,
.zoom-label,
.size-label {
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.zoom-label {
  min-width: 34px;
  text-align: center;
}

.apm-notice {
  flex: none;
  margin: 0;
  padding: 8px 14px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

@media (max-width: 760px) {
  .apm-bar {
    flex-wrap: wrap;
    max-height: none;
    padding: 6px 8px;
    gap: 6px;
  }

  .apm-bar-main {
    flex-wrap: wrap;
    flex-basis: 100%;
  }

  .apm-bar-actions {
    flex-wrap: wrap;
    justify-content: flex-end;
    flex-basis: 100%;
  }

  .tab {
    max-width: 170px;
    min-height: var(--tap-min, 44px);
  }

  .icon-control,
  .text-control,
  .scope-btn {
    min-height: var(--tap-min, 44px);
    min-width: var(--tap-min, 44px);
  }

  .newtab {
    min-height: var(--tap-min, 44px);
  }
}
</style>
