<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { api, ApiError } from '../api'
import { isDesktopShell } from '../platform'
import { taskError } from '../tasks/tasksApi'
import {
  desktopPreviewLimitMessage,
  exceedsDesktopPreviewLimit,
  fetchSharedBlob,
  fetchSharedText,
  isAbortError,
  type PreviewAttachmentItem,
} from './attachmentPreview'

const props = defineProps<{
  item: PreviewAttachmentItem | null
}>()

const emit = defineEmits<{
  'update:zoom': [percent: number]
  'key-command': [key: string]
}>()

const loading = ref(false)
const error = ref('')
const unavailable = ref(false)
const blobUrl = ref<string | null>(null)
const htmlDoc = ref('')
const interactiveUrl = ref('')
const interactiveFrame = ref<HTMLIFrameElement | null>(null)
const interactiveReady = ref(false)
const interactiveBusy = ref(false)
const interactiveFallback = ref('')
let interactiveNonce = ''
let interactiveTimeout: number | undefined
const textContent = ref('')
const textWrap = ref(true)
const copied = ref(false)
const downloading = ref(false)
const zoom = ref(100)
const actualSize = ref(false)
const panning = ref(false)
const imageBox = ref<HTMLElement | null>(null)
const iframeEl = ref<HTMLIFrameElement | null>(null)
let frameDocument: Document | null = null
let loadSeq = 0
let unmounted = false
let visibilityEpoch = 0
let checkedVisibilityEpoch = 0
let controller: AbortController | null = null
let drag: { x: number; y: number; left: number; top: number } | null = null

const isVideo = computed(() => {
  const type = (props.item?.contentType ?? '').toLowerCase()
  return type.startsWith('video/') || /\.mp4$/i.test(props.item?.fileName ?? '')
})

const imageStyle = computed(() => ({ transform: `scale(${zoom.value / 100})` }))

const zoomLabel = computed(() => `${zoom.value}%`)

function formatSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(bytes < 10 * 1024 * 1024 ? 1 : 0)} MB`
}

function detachFrameKeyboard() {
  frameDocument?.removeEventListener('keydown', onFrameKeydown, true)
  frameDocument = null
}

function onFrameKeydown(event: KeyboardEvent) {
  if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey) return
  const key = event.key
  if (!['Escape', 'ArrowLeft', 'ArrowRight', '+', '=', '-', '0'].includes(key)) return
  const target = event.target as HTMLElement | null
  const editable = target?.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target?.tagName ?? '')
  if (editable && key !== 'Escape') return
  event.preventDefault()
  event.stopImmediatePropagation()
  emit('key-command', key)
}

function onIframeLoad() {
  detachFrameKeyboard()
  frameDocument = iframeEl.value?.contentDocument ?? null
  frameDocument?.addEventListener('keydown', onFrameKeydown, true)
}

function revoke() {
  if (blobUrl.value) {
    URL.revokeObjectURL(blobUrl.value)
    blobUrl.value = null
  }
}

function cancel() {
  controller?.abort()
  controller = null
  loading.value = false
  panning.value = false
  drag = null
}

function clearResource() {
  detachFrameKeyboard()
  revoke()
  htmlDoc.value = ''
  closeInteractive()
  interactiveBusy.value = false
  interactiveFallback.value = ''
  textContent.value = ''
}

function setZoom(next: number) {
  zoom.value = Math.min(400, Math.max(25, Math.round(next / 25) * 25))
  emit('update:zoom', zoom.value)
}

function zoomIn() {
  setZoom(zoom.value + 25)
}

function zoomOut() {
  setZoom(zoom.value - 25)
}

function resetZoom() {
  actualSize.value = false
  setZoom(100)
}

function toggleActualSize() {
  actualSize.value = !actualSize.value
  if (actualSize.value) setZoom(100)
  emit('update:zoom', zoom.value)
}

function onWheel(event: WheelEvent) {
  event.preventDefault()
  if (event.deltaY < 0) zoomIn()
  else zoomOut()
}

function onPointerDown(event: PointerEvent) {
  if (zoom.value <= 100 || !imageBox.value) return
  panning.value = true
  drag = {
    x: event.clientX,
    y: event.clientY,
    left: imageBox.value.scrollLeft,
    top: imageBox.value.scrollTop,
  }
  ;(event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId)
}

function onPointerMove(event: PointerEvent) {
  if (!panning.value || !drag || !imageBox.value) return
  imageBox.value.scrollLeft = drag.left - (event.clientX - drag.x)
  imageBox.value.scrollTop = drag.top - (event.clientY - drag.y)
}

function onPointerUp() {
  panning.value = false
  drag = null
}

async function copyContent() {
  try {
    await navigator.clipboard.writeText(textContent.value)
    copied.value = true
    window.setTimeout(() => { copied.value = false }, 1500)
  } catch {
    copied.value = false
  }
}

const fallbackMessages: Record<string, string> = {
  external_resources: '附件依赖沙箱无法加载的外部资源或网络接口，已保留净化预览。',
  high_risk_content: '附件未通过安全检查，已保留净化预览。',
  file_too_large: '附件超过交互预览大小限制，已保留净化预览。',
  asset_limit_exceeded: '附件超过交互预览资源限制，已保留净化预览。',
  viewer_origin_unconfigured: '当前地址无法提供交互预览，已保留净化预览。',
}

function closeInteractive() {
  window.clearTimeout(interactiveTimeout)
  interactiveUrl.value = ''
  interactiveNonce = ''
  interactiveReady.value = false
}

function onInteractiveMessage(event: MessageEvent) {
  if (!interactiveNonce || event.origin !== 'null' || event.source !== interactiveFrame.value?.contentWindow
    || event.data?.channel !== 'vk-html-preview' || event.data?.nonce !== interactiveNonce
    || event.data?.type !== 'height') return
  window.clearTimeout(interactiveTimeout)
  interactiveReady.value = true
}

async function openInteractive() {
  const item = props.item
  if (!item?.previewPath || isDesktopShell() || interactiveBusy.value) return
  const seq = loadSeq
  interactiveBusy.value = true
  interactiveFallback.value = ''
  try {
    const result = await api<{ url?: string; bridgeNonce?: string; fallbackReason?: string }>(
      item.previewPath + '-ticket', { method: 'POST' })
    if (seq !== loadSeq) return
    if (!result.url || !/^\/v1\/viewer\/html-preview\/attachment\/[a-zA-Z0-9_-]+$/.test(result.url)
      || !result.bridgeNonce) {
      interactiveFallback.value = fallbackMessages[result.fallbackReason ?? ''] ?? '此附件无法交互预览，已保留净化预览。'
      return
    }
    interactiveNonce = result.bridgeNonce
    interactiveUrl.value = result.url
    interactiveTimeout = window.setTimeout(() => {
      closeInteractive()
      interactiveFallback.value = '交互预览未能加载，已保留净化预览。'
    }, 5000)
  } catch (cause) {
    if (seq === loadSeq) interactiveFallback.value = '交互预览未能加载，已保留净化预览。' + taskError(cause)
  } finally {
    if (seq === loadSeq) interactiveBusy.value = false
  }
}

async function load() {
  const seq = ++loadSeq
  cancel()
  clearResource()
  error.value = ''
  unavailable.value = false
  actualSize.value = false
  setZoom(100)

  checkedVisibilityEpoch = visibilityEpoch
  const item = props.item
  if (!item || item.previewKind === 'none' || !item.previewable) return
  if ((item.previewKind === 'image' || item.previewKind === 'media') && exceedsDesktopPreviewLimit(item.sizeBytes)) {
    error.value = desktopPreviewLimitMessage(item.fileName)
    return
  }

  loading.value = true
  const current = new AbortController()
  controller = current
  try {
    if (item.previewKind === 'image' || item.previewKind === 'media') {
      const blob = await fetchSharedBlob(item.contentPath, current.signal)
      if (seq !== loadSeq) return
      if (!await recheckBeforePublish(seq, item, current.signal)) return
      if (unmounted || seq !== loadSeq || current.signal.aborted) return
      blobUrl.value = URL.createObjectURL(blob)
    } else if (item.previewKind === 'html_sandbox') {
      if (!item.previewPath) throw new Error('该附件暂不支持在线预览。')
      const html = await fetchSharedText(withWide(item.previewPath), current.signal)
      if (seq !== loadSeq) return
      if (!await recheckBeforePublish(seq, item, current.signal)) return
      if (unmounted || seq !== loadSeq || current.signal.aborted) return
      htmlDoc.value = html
    } else if (item.previewKind === 'text') {
      const text = await fetchSharedText(item.previewPath ?? item.contentPath, current.signal)
      if (seq !== loadSeq) return
      if (!await recheckBeforePublish(seq, item, current.signal)) return
      if (unmounted || seq !== loadSeq || current.signal.aborted) return
      textContent.value = text
    }
  } catch (caught) {
    if (seq !== loadSeq || isAbortError(caught)) return
    if (caught instanceof ApiError && [401, 403, 404].includes(caught.status)) {
      unavailable.value = true
      clearResource()
    } else {
      error.value = caught instanceof Error && !(caught instanceof ApiError)
        ? caught.message
        : taskError(caught)
    }
  } finally {
    if (!unmounted && seq === loadSeq) {
      loading.value = false
      if (controller === current) controller = null
      if (checkedVisibilityEpoch < visibilityEpoch && !document.hidden && !unavailable.value && !error.value) {
        void verifyWhenVisible()
      }
    }
  }
}

async function recheckBeforePublish(
  seq: number,
  item: PreviewAttachmentItem,
  signal: AbortSignal,
): Promise<boolean> {
  const valid = () => !unmounted && !signal.aborted && seq === loadSeq
  if (!item.metadataPath) return valid()
  while (checkedVisibilityEpoch < visibilityEpoch) {
    if (!valid() || document.hidden) break
    const targetEpoch = visibilityEpoch
    await api(item.metadataPath, { networkOnly: true, signal })
    if (!valid()) return false
    checkedVisibilityEpoch = targetEpoch
  }
  return valid()
}

function withWide(path: string): string {
  const params = 'theme=light&wide=1'
  return path.includes('?') ? `${path}&${params}` : `${path}?${params}`
}

async function verifyWhenVisible() {
  if (document.hidden || unmounted) return
  visibilityEpoch += 1
  if (loading.value) return
  const item = props.item
  if (!item?.metadataPath) return
  const seq = loadSeq
  while (checkedVisibilityEpoch < visibilityEpoch) {
    if (document.hidden || unmounted || seq !== loadSeq) return
    const targetEpoch = visibilityEpoch
    try {
      await api(item.metadataPath, { networkOnly: true })
    } catch (caught) {
      if (seq !== loadSeq || !(caught instanceof ApiError) || ![401, 403, 404].includes(caught.status)) return
      cancel()
      clearResource()
      unavailable.value = true
      error.value = ''
      return
    }
    if (unmounted || seq !== loadSeq) return
    checkedVisibilityEpoch = targetEpoch
  }
}

async function downloadItem() {
  const item = props.item
  if (!item || downloading.value) return
  downloading.value = true
  error.value = ''
  try {
    await item.download()
  } catch (caught) {
    if (caught instanceof ApiError && [401, 403, 404].includes(caught.status)) {
      unavailable.value = true
    } else {
      error.value = caught instanceof Error ? caught.message : '下载失败，请稍后重试。'
    }
  } finally {
    downloading.value = false
  }
}

watch(() => [props.item?.key, props.item?.contentPath, props.item?.previewPath, props.item?.previewKind], load, {
  immediate: true,
})

onMounted(() => {
  document.addEventListener('visibilitychange', verifyWhenVisible)
  window.addEventListener('message', onInteractiveMessage)
})
onBeforeUnmount(() => {
  unmounted = true
  document.removeEventListener('visibilitychange', verifyWhenVisible)
  window.removeEventListener('message', onInteractiveMessage)
  closeInteractive()
  loadSeq++
  detachFrameKeyboard()
  cancel()
  revoke()
})

defineExpose({ zoomIn, zoomOut, resetZoom, toggleActualSize })
</script>

<template>
  <div class="preview-stage" :class="'kind-' + (item?.previewKind ?? 'none')">
    <p v-if="error" class="stage-alert" role="alert">{{ error }}</p>
    <p v-else-if="unavailable" class="stage-alert" role="alert">附件不可用或已失去访问权限。</p>
    <p v-else-if="loading" class="stage-loading" role="status">正在加载附件预览…</p>

    <template v-else-if="item?.previewKind === 'image' && blobUrl">
      <div
        ref="imageBox"
        class="stage-image"
        :class="{ 'is-actual': actualSize, 'is-panning': panning }"
        @wheel.prevent="onWheel"
        @pointerdown="onPointerDown"
        @pointermove="onPointerMove"
        @pointerup="onPointerUp"
        @pointercancel="onPointerUp"
      >
        <img
          :src="blobUrl"
          :alt="item.fileName"
          :style="imageStyle"
          role="button"
          tabindex="0"
          :aria-pressed="actualSize"
          :aria-label="actualSize ? '恢复适应窗口显示' : '按原始比例查看图片'"
          @click="toggleActualSize"
          @keydown.enter.prevent="toggleActualSize"
          @keydown.space.prevent="toggleActualSize"
        />
      </div>
    </template>

    <template v-else-if="item?.previewKind === 'media' && blobUrl">
      <div class="stage-media">
        <video v-if="isVideo" :src="blobUrl" controls playsinline class="media-video" />
        <audio v-else :src="blobUrl" controls class="media-audio" />
      </div>
    </template>

    <template v-else-if="item?.previewKind === 'html_sandbox' && htmlDoc">
      <button v-if="!isDesktopShell() && item.fileName.toLowerCase().endsWith('.html')" type="button" class="secondary-button"
        :disabled="interactiveBusy || (!!interactiveUrl && !interactiveReady)"
        @click="interactiveReady ? closeInteractive() : openInteractive()">{{ interactiveReady ? '净化预览' : '交互预览' }}</button>
      <p v-if="interactiveFallback" class="stage-alert" role="status">{{ interactiveFallback }}</p>
      <iframe v-if="interactiveUrl" v-show="interactiveReady" ref="interactiveFrame"
        :src="interactiveUrl" title="附件交互预览" class="attachment-preview-iframe"
        sandbox="allow-scripts" referrerpolicy="no-referrer" />
      <iframe v-show="!interactiveReady"
        ref="iframeEl"
        class="sandbox-frame"
        :srcdoc="htmlDoc"
        sandbox="allow-same-origin allow-popups allow-popups-to-escape-sandbox"
        referrerpolicy="no-referrer"
        :title="item.fileName"
        @load="onIframeLoad"
      />
    </template>

    <template v-else-if="item?.previewKind === 'text'">
      <div class="stage-text-wrap">
        <div class="stage-text-tools">
          <button type="button" class="text-tool" @click="textWrap = !textWrap">
            {{ textWrap ? '关闭自动换行' : '自动换行' }}
          </button>
          <button type="button" class="text-tool" @click="copyContent">
            {{ copied ? '已复制' : '复制内容' }}
          </button>
        </div>
        <pre class="stage-text" :class="{ 'is-wrapped': textWrap }"><code>{{ textContent }}</code></pre>
      </div>
    </template>

    <div v-else-if="item" class="stage-none">
      <div class="none-card">
        <span class="none-kind">{{ (item.contentType ?? '未知类型').split(';', 2)[0] }}</span>
        <h3 :title="item.fileName">{{ item.fileName }}</h3>
        <dl>
          <dt>体积</dt>
          <dd>{{ formatSize(item.sizeBytes) }}</dd>
          <template v-if="item.sha256">
            <dt>SHA-256</dt>
            <dd class="none-sha">{{ item.sha256 }}</dd>
          </template>
        </dl>
        <p>此格式暂不支持在线预览，请下载后查看。</p>
        <button type="button" class="primary-button" :disabled="downloading" @click="downloadItem">
          {{ downloading ? '正在下载…' : '下载附件' }}
        </button>
      </div>
    </div>

    <div v-else class="stage-empty">选择一个附件开始预览。</div>

    <p v-if="item?.previewKind === 'image' && blobUrl" class="stage-zoom-readout" aria-live="polite">
      {{ zoomLabel }}
    </p>
  </div>
</template>

<style scoped>
.preview-stage {
  position: relative;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  min-width: 0;
  background: var(--canvas);
}

.stage-alert {
  margin: 16px;
  padding: 10px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: var(--danger);
  font-size: 13px;
}

.stage-loading,
.stage-empty {
  margin: auto;
  padding: 40px 12px;
  color: var(--muted);
  font-size: 13px;
}

.stage-image {
  display: grid;
  place-items: center;
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 12px;
  cursor: default;
}

.stage-image.is-actual {
  cursor: grab;
}

.stage-image.is-panning {
  cursor: grabbing;
}

.stage-image img {
  max-width: 100%;
  max-height: 100%;
  object-fit: contain;
  transform-origin: center center;
  cursor: zoom-in;
  border-radius: 4px;
  transition: transform 0.08s ease-out;
}

.stage-image.is-actual img {
  max-width: none;
  max-height: none;
  width: auto;
  height: auto;
  cursor: zoom-out;
  transition: none;
}

.stage-image img:focus-visible {
  outline: 2px solid var(--control-focus, #0b6b5f);
  outline-offset: 3px;
}

.stage-media {
  display: grid;
  place-items: center;
  flex: 1;
  min-height: 0;
  padding: 16px;
}

.media-video {
  width: 100%;
  height: 100%;
  max-height: 100%;
  object-fit: contain;
  border-radius: 6px;
  background: #000;
}

.media-audio {
  width: min(560px, 100%);
}

.sandbox-frame, .attachment-preview-iframe {
  flex: 1;
  min-height: 0;
  width: 100%;
  height: 100%;
  border: 0;
  background: #fff;
}

.stage-text-wrap {
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  padding: 12px;
  gap: 8px;
}

.stage-text-tools {
  display: flex;
  gap: 8px;
  justify-content: flex-end;
}

.text-tool {
  min-height: 28px;
  padding: 2px 8px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: #fff;
  color: var(--ink-2);
  font-size: 12px;
}

.stage-text {
  flex: 1;
  min-height: 0;
  margin: 0;
  padding: 14px;
  overflow: auto;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: #f8fafb;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 12.5px;
  line-height: 1.6;
  white-space: pre;
  word-break: normal;
}

.stage-text.is-wrapped {
  white-space: pre-wrap;
  word-break: break-word;
}

.stage-none {
  display: grid;
  place-items: center;
  flex: 1;
  min-height: 0;
  padding: 24px;
}

.none-card {
  display: grid;
  gap: 10px;
  justify-items: center;
  max-width: 460px;
  padding: 28px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--surface);
  text-align: center;
}

.none-kind {
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11px;
  font-weight: 650;
}

.none-card h3 {
  margin: 0;
  font-size: 16px;
  overflow-wrap: anywhere;
}

.none-card dl {
  display: grid;
  grid-template-columns: auto minmax(0, 1fr);
  gap: 4px 12px;
  margin: 0;
  font-size: 12px;
  text-align: left;
}

.none-card dt {
  color: var(--muted);
}

.none-card dd {
  margin: 0;
  color: var(--ink-2);
  overflow-wrap: anywhere;
}

.none-sha {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 10.5px;
}

.none-card p {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
}

.stage-zoom-readout {
  position: absolute;
  right: 12px;
  bottom: 10px;
  margin: 0;
  padding: 2px 8px;
  border-radius: 999px;
  background: rgba(20, 35, 32, 0.72);
  color: #fff;
  font-size: 11px;
  font-variant-numeric: tabular-nums;
}

@media (max-width: 760px) {
  .stage-image {
    padding: 6px;
  }

  .text-tool {
    min-height: var(--tap-min, 44px);
  }
}
</style>
