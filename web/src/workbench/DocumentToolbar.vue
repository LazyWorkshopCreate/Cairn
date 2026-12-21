<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useContainerWidth } from '../composables/useContainerMetrics'
import UiIcon from '../shared/UiIcon.vue'
import type { FileNode } from '../api'

const props = defineProps<{
  node: FileNode
  workspaceName: string
  canShare: boolean
  canWrite: boolean
  offline?: boolean
  canCreateTask: boolean
  highRisk: boolean
  dirty: boolean
  busy: boolean
  historical: boolean
  historyOpen: boolean
  revision: number | null
  preview: HTMLIFrameElement | null
}>()
const panel = defineModel<'tree' | 'source' | 'preview' | 'split'>('panel', { required: true })
const theme = defineModel<'light' | 'dark'>('theme', { required: true })
const wide = defineModel<boolean>('wide', { required: true })
const discussion = defineModel<boolean>('discussion', { required: true })
const emit = defineEmits<{
  save: []
  history: []
  share: []
  download: []
  reload: []
  fullscreen: []
  task: []
}>()
const toolbar = ref<HTMLElement>()
const fileButton = ref<HTMLButtonElement>()
const moreButton = ref<HTMLButtonElement>()
const popup = ref<'information' | 'more' | 'outline' | null>(null)
const { isNarrow } = useContainerWidth(toolbar, { threshold: 560, hysteresis: 12 })
const reading = computed(() => props.node.previewOnly || panel.value === 'preview' || panel.value === 'tree')
const editable = computed(() => props.canWrite && !props.historical && !props.node.previewOnly)
const direct = computed(() => reading.value && !isNarrow.value && !props.dirty)
const path = computed(() => props.node.path.split('/').slice(0, -1))
const historyLabel = computed(() => props.revision === null ? '版本历史' : `版本历史 (v${props.revision})`)
const headings = ref<{ title: string; depth: number }[]>([])

function close(restoreFocus = false) {
  if (!popup.value) return
  const trigger = popup.value === 'information' ? fileButton : moreButton
  popup.value = null
  if (restoreFocus) trigger.value?.focus()
}

function toggle(which: 'information' | 'more') {
  if (popup.value === which) return close(true)
  popup.value = which
  void nextTick(() => toolbar.value?.querySelector<HTMLElement>('[data-tools-popup]')?.focus())
}

function dismiss(event: Event) {
  if (event.target instanceof Node && !toolbar.value?.contains(event.target)) close()
}

function onKey(event: KeyboardEvent) {
  if (event.key === 'Escape' && popup.value) {
    event.preventDefault()
    close(true)
  }
}

// 仅读取应用托管的静态预览框，交互 HTML 不传入此引用。标题按纯文本渲染。
function headingElements() {
  return props.preview?.contentDocument?.querySelectorAll<HTMLElement>('.knowledge-preview :is(h1,h2,h3,h4,h5,h6)') ?? []
}
function showOutline() {
  headings.value = Array.from(headingElements(), el => ({
    title: el.textContent?.trim() || '无标题',
    depth: Number(el.localName.slice(1)),
  }))
  popup.value = 'outline'
  void nextTick(() => toolbar.value?.querySelector<HTMLElement>('[data-tools-popup]')?.focus())
}
function jump(index: number) {
  close()
  props.preview?.focus()
  headingElements()[index]?.scrollIntoView({ block: 'start' })
}
function switchPanel(next: 'source' | 'preview' | 'split') {
  close()
  panel.value = next
}

watch([() => props.node.id, () => props.preview, isNarrow, panel], () => close())
onMounted(() => {
  document.addEventListener('pointerdown', dismiss)
  document.addEventListener('focusin', dismiss)
  document.addEventListener('keydown', onKey)
})
onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', dismiss)
  document.removeEventListener('focusin', dismiss)
  document.removeEventListener('keydown', onKey)
})
</script>

<template>
  <header ref="toolbar" class="document-header editor-toolbar" :class="{ 'is-narrow': isNarrow }">
    <div class="document-path" :title="node.path">
      <template v-if="!isNarrow">
        <span class="path-space">{{ workspaceName }}</span><UiIcon name="right" :size="13" />
        <template v-if="path.length">
          <span class="path-folder">{{ path.join(' / ') }}</span><UiIcon name="right" :size="13" />
        </template>
      </template>
      <button ref="fileButton" type="button" class="file-title" :aria-expanded="popup === 'information'"
        :title="node.path + ' · 文档信息'" @click="toggle('information')">
        <span>{{ node.name }}</span>
        <span v-if="highRisk" class="security-risk-badge high">高危内容</span>
      </button>
    </div>
    <div v-if="popup === 'information'" tabindex="-1" data-tools-popup class="file-index-panel"
      :class="{ 'has-high-risk': highRisk }" role="region" aria-label="文档信息">
      <div class="index-path">{{ node.path }}</div>
      <slot name="details" />
    </div>
    <div class="editor-toolbar-actions">
      <span v-if="dirty" class="unsaved-label">未保存</span>
      <template v-if="direct && !node.previewOnly">
        <button type="button" class="toolbar-icon-button" aria-label="讨论与批注" title="讨论与批注"
          :aria-pressed="discussion" @click="discussion = !discussion"><UiIcon name="note" /></button>
        <button type="button" class="toolbar-icon-button" aria-label="版本历史" :title="historyLabel"
          :aria-pressed="historyOpen" @click="emit('history')"><UiIcon name="history" /></button>
        <span class="tool-divider" />
      </template>
      <button v-if="reading && canShare && !dirty" type="button" class="secondary-button share-document"
        title="分享" aria-label="分享" @click="emit('share')">
        <UiIcon name="share" :size="16" /><span v-if="!isNarrow">分享</span>
      </button>
      <template v-if="!node.previewOnly">
        <div v-if="!reading" class="desktop-tabs" role="tablist" aria-label="文档模式">
          <button type="button" role="tab" :aria-selected="panel === 'source'" @click="switchPanel('source')">源码</button>
          <button type="button" role="tab" :aria-selected="panel === 'preview'" @click="switchPanel('preview')">预览</button>
          <button type="button" role="tab" :aria-selected="panel === 'split'" @click="switchPanel('split')">并排</button>
        </div>
        <button v-else type="button" :class="editable && !dirty ? 'primary-button' : 'secondary-button'"
          @click="switchPanel('source')">
          <UiIcon :name="editable ? 'edit' : 'code'" :size="16" />
          {{ !editable ? '查看源码' : dirty ? '继续编辑' : '编辑' }}
        </button>
        <button v-if="editable && (!reading || dirty)" type="button" class="primary-button save-icon-button"
          :aria-label="busy ? '保存中' : '保存'" title="保存 (Ctrl/⌘ S)" :disabled="!dirty || busy" @click="emit('save')">
          <UiIcon name="save" :size="16" />{{ busy ? '保存中' : '保存' }}
        </button>
      </template>
      <div class="toolbar-more-wrap">
        <button ref="moreButton" type="button" class="toolbar-more-btn" aria-label="更多工具" title="更多工具"
          :aria-expanded="popup === 'more' || popup === 'outline'" @click="toggle('more')">
          <UiIcon name="dots" :size="20" />
          <span v-if="theme === 'dark' || wide" class="toolbar-more-dot" />
        </button>
        <div v-if="popup === 'more'" tabindex="-1" data-tools-popup class="toolbar-more-menu"
          role="group" aria-label="更多文档工具" @click="close(true)">
          <slot name="browse" />
          <button v-if="!node.previewOnly && panel !== 'split'" class="toolbar-more-item" @click="switchPanel('split')">
            <UiIcon name="split" />并排{{ editable ? '编辑' : '查看' }}
          </button>
          <button v-if="preview && panel !== 'source'" class="toolbar-more-item" @click.stop="showOutline"><UiIcon name="list" />本文目录</button>
          <template v-if="!direct && !node.previewOnly">
            <button class="toolbar-more-item" :aria-pressed="discussion" @click="discussion = !discussion"><UiIcon name="note" />讨论与批注</button>
            <button class="toolbar-more-item" @click="emit('history')"><UiIcon name="history" />{{ historyLabel }}</button>
          </template>
          <button v-if="canShare && (!reading || dirty)" class="toolbar-more-item" @click="emit('share')"><UiIcon name="share" />分享</button>
          <button v-if="canCreateTask" class="toolbar-more-item" @click="emit('task')"><UiIcon name="tasks" />新建关联任务</button>
          <template v-if="panel !== 'source'">
            <button class="toolbar-more-item" @click="emit('fullscreen')"><UiIcon name="full" />专注阅读</button>
            <button class="toolbar-more-item" :aria-pressed="wide" @click="wide = !wide"><UiIcon name="wide" />不限宽度</button>
            <button class="toolbar-more-item" :aria-pressed="theme === 'dark'" @click="theme = theme === 'dark' ? 'light' : 'dark'">
              <UiIcon name="moon" />深色预览
            </button>
          </template>
          <button v-if="!node.previewOnly" class="toolbar-more-item" @click="emit('download')"><UiIcon name="download" />下载</button>
          <button v-if="editable && !offline" class="toolbar-more-item" @click="emit('reload')"><UiIcon name="reload" />重新载入</button>
        </div>
        <div v-if="popup === 'outline'" tabindex="-1" data-tools-popup class="toolbar-more-menu document-outline" role="region" aria-label="本文目录">
          <p>本文目录</p>
          <p v-if="!headings.length">本文没有标题</p>
          <button v-for="(h, index) of headings" :key="index" class="toolbar-more-item"
            :style="{ paddingLeft: 10 + (h.depth - 1) * 12 + 'px' }" @click="jump(index)">{{ h.title }}</button>
        </div>
      </div>
    </div>
  </header>
</template>

<style scoped>
.document-header.editor-toolbar {
  flex: none; flex-wrap: nowrap; height: var(--document-bar, 60px); padding: 0 16px 0 22px; gap: 10px;
  position: relative; z-index: 14; background: var(--surface);
}
.document-path, .file-title, .editor-toolbar-actions, .desktop-tabs, .toolbar-more-item {
  display: flex; align-items: center; gap: 8px; min-width: 0;
}
.document-path { flex: 1; color: var(--muted); font-size: 13px; }
.document-path svg { flex: none; }
.document-path span { white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
.path-folder { max-width: 34%; }
.path-space { max-width: 24%; }
.file-title { border: 0; padding: 5px 0; background: transparent; font-weight: 650; color: var(--ink); }
.file-title:hover, .file-title[aria-expanded="true"] { color: var(--accent); }
.file-title .security-risk-badge { flex: none; }
.editor-toolbar-actions { flex: none; }
.editor-toolbar-actions > button {
  display: inline-flex; align-items: center; justify-content: center; gap: 6px;
  padding: 5px 11px; height: 34px; min-height: 34px; white-space: nowrap;
}
.editor-toolbar-actions > .toolbar-icon-button { padding: 0; width: 32px; color: var(--muted); }
.editor-toolbar-actions > .toolbar-icon-button[aria-pressed="true"] { background: var(--accent-soft); color: var(--accent); }
.toolbar-icon-button svg { width: 18px; height: 18px; }
.tool-divider { height: 20px; width: 1px; background: var(--line); margin: 0 4px; }
.desktop-tabs { background: var(--canvas); padding: 3px; border-radius: 7px; gap: 0; }
.desktop-tabs button {
  min-height: 28px; padding: 0 10px; background: transparent; border: none; color: var(--ink-2); border-radius: 5px;
}
.desktop-tabs button[aria-selected="true"] {
  box-shadow: var(--refined-shadow); color: var(--accent); background: var(--surface); font-weight: 650;
}
.unsaved-label { font-size: 12px; color: #805618; }
.toolbar-more-wrap { position: relative; }
.toolbar-more-btn {
  display: grid; place-items: center; width: 32px; height: 32px; position: relative;
  border-radius: 6px; background: transparent; color: var(--muted); border: 0;
}
.toolbar-more-btn:hover, .toolbar-more-btn[aria-expanded="true"], .desktop-tabs button:hover, .toolbar-more-item:hover {
  background: var(--accent-soft); color: var(--accent);
}
.toolbar-more-dot { width: 5px; height: 5px; border-radius: 50%; background: var(--accent); position: absolute; top: 4px; right: 0; }
[data-tools-popup] {
  position: absolute; background: white; border: 1px solid var(--line); box-shadow: var(--refined-shadow-pop);
  max-height: min(65vh, 510px); border-radius: 10px; overflow: auto; color: var(--ink-2);
}
.file-index-panel { left: 14px; top: calc(100% - 4px); width: min(540px, calc(100% - 28px)); }
.index-path { font-size: 14px; font-weight: 650; padding: 14px 16px 4px; overflow-wrap: anywhere; }
.file-index-panel :deep(.index-status) { font-size: 12px; margin: 0 16px 12px; color: var(--muted); }
.file-index-panel :deep(.index-details) { padding-block: 14px; }
.toolbar-more-menu { right: 0; top: calc(100% + 6px); padding: 5px; width: 198px; }
.toolbar-more-item {
  width: 100%; min-height: 34px; padding: 6px 9px; border: 0; background: transparent;
  border-radius: 5px; font-size: 13px; text-align: left; color: inherit;
}
.toolbar-more-item svg { color: var(--muted); width: 16px; }
.toolbar-more-item[aria-pressed="true"]::after { content: '✓'; margin-left: auto; color: var(--accent); }
.document-outline { width: min(310px, 80vw); }
.document-outline .toolbar-more-item { overflow-wrap: anywhere; }
.document-outline p { margin: 8px; font-weight: 650; }
.editor-toolbar.is-narrow { padding-inline: 10px; }
.is-narrow .editor-toolbar-actions { gap: 4px; }
.is-narrow .desktop-tabs button { padding-inline: 6px; }
.is-narrow .save-icon-button svg { display: none; }
.is-narrow .unsaved-label { width: 7px; height: 7px; background: #af6612; border-radius: 50%; font-size: 0; }
.is-narrow .share-document { padding: 4px 8px; }
.is-narrow :deep(.index-details) { grid-template-columns: 1fr; }
</style>
