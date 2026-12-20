<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import type { PreviewContentPayload } from './documentEnhancer'
import { buildViewerDiagramSrcdoc, safeViewerMediaUrl, sanitizeViewerHtml } from './sanitizeViewerHtml'

/**
 * 预览内容全屏查看器（桌面与手机共用）。
 *
 * - 图表与图片：等比缩放 + 拖拽平移 + 适应屏幕，图表另可查看 / 复制 Mermaid 源码；
 * - 表格：整屏滚动看表，表头吸顶，另给一档字号缩放便于密表核对。
 *
 * 交互与可访问性沿用手机端既有约定：Esc 关闭、Tab 循环、关闭后把焦点还给预览 iframe 内的触发按钮、
 * 打开期间锁滚动。
 */
const props = defineProps<{ open: boolean; payload: PreviewContentPayload | null }>()
const emit = defineEmits<{ close: [] }>()

const MIN_SCALE = 0.25
const MAX_SCALE = 6
const MIN_TABLE_SCALE = 0.6
const MAX_TABLE_SCALE = 2.4
const PAN_STEP = 48

const dialog = ref<HTMLElement | null>(null)
const stage = ref<HTMLElement | null>(null)
const canvas = ref<HTMLElement | null>(null)
const closeButton = ref<HTMLButtonElement | null>(null)

const scale = ref(1)
/** 内容在 100% 时的布局尺寸。放大通过改这个宽度重排，向量图才会按新尺寸重新光栅化。 */
const baseWidth = ref(0)
const baseHeight = ref(0)
const offsetX = ref(0)
const offsetY = ref(0)
const tableScale = ref(1)
const sourceVisible = ref(false)
const copyState = ref<'idle' | 'copied' | 'failed'>('idle')

const kind = computed(() => props.payload?.kind ?? 'diagram')
const isTable = computed(() => kind.value === 'table')
// 表格仍在宿主内渲染（已剥离样式）；图表改由零出网 sandbox iframe 承载，宿主 DOM 不注入 <style>。
const safeHtml = computed(() => props.payload && kind.value === 'table'
  ? sanitizeViewerHtml(props.payload.html, 'table')
  : '')
const diagramSrcdoc = computed(() => kind.value === 'diagram' && props.payload
  ? buildViewerDiagramSrcdoc(props.payload.html)
  : '')
const safeMediaUrl = computed(() => kind.value === 'image' && props.payload ? safeViewerMediaUrl(props.payload.source) : '')
const title = computed(() => kind.value === 'table' ? '表格查看' : kind.value === 'image' ? '图片查看' : '图表查看')
const scaleLabel = computed(() => Math.round(scale.value * 100) + '%')
const tableScaleLabel = computed(() => Math.round(tableScale.value * 100) + '%')
const copyLabel = computed(() => copyState.value === 'copied' ? '已复制' : copyState.value === 'failed' ? '复制失败，请手动选择' : '复制源码')
const canvasStyle = computed(() => {
  const style: Record<string, string> = {
    transform: 'translate(' + offsetX.value + 'px, ' + offsetY.value + 'px)'
  }
  // 缩放走布局尺寸而不是 transform：transform 放大会复用原始分辨率的光栅位图，图就糊了。
  if (baseWidth.value > 0) style.width = baseWidth.value * scale.value + 'px'
  return style
})
// 图表 iframe 跟随 100% 基准尺寸等比缩放；高度显式给出，避免 iframe 内部文档把舞台撑开。
const diagramFrameStyle = computed(() => baseHeight.value > 0
  ? { height: Math.max(1, Math.round(baseHeight.value * scale.value)) + 'px' }
  : {})
const tableStyle = computed(() => ({ '--pcv-table-scale': String(tableScale.value) }))

let restoreFocus: HTMLElement | null = null
let restoreInnerFocus: HTMLElement | null = null
let bodyOverflow = ''
let wasOpen = false
let copyTimer: number | undefined
let dragState: { pointerId: number; startX: number; startY: number; originX: number; originY: number } | null = null

function setScale(next: number) {
  const clamped = Math.min(MAX_SCALE, Math.max(MIN_SCALE, next))
  scale.value = Math.round(clamped * 100) / 100
}

function zoomIn() {
  setScale(scale.value * 1.25)
  clampOffsets()
}

function zoomOut() {
  setScale(scale.value / 1.25)
  clampOffsets()
}

function reset() {
  scale.value = 1
  offsetX.value = 0
  offsetY.value = 0
  tableScale.value = 1
}

/** 以 100% 布局尺寸为基准把整张图适配到舞台内；矢量图表允许适度放大（上限 2 倍）以保证清晰可读，位图不超过 1 倍。 */
function fitToScreen() {
  const stageElement = stage.value
  if (!stageElement || !baseWidth.value || !baseHeight.value) {
    reset()
    return
  }
  const availableWidth = stageElement.clientWidth - 32
  const availableHeight = stageElement.clientHeight - 32
  if (availableWidth <= 0 || availableHeight <= 0) {
    reset()
    return
  }
  const maxFitScale = kind.value === 'diagram' ? 2 : 1
  setScale(Math.min(availableWidth / baseWidth.value, availableHeight / baseHeight.value, maxFitScale))
  offsetX.value = 0
  offsetY.value = 0
}

function parseViewBoxSize(raw: string | null): { width: number; height: number } | null {
  if (!raw) return null
  const parts = raw.trim().split(/[\s,]+/).map(Number)
  if (parts.length === 4 && Number.isFinite(parts[2]) && Number.isFinite(parts[3]) && parts[2] > 0 && parts[3] > 0) {
    return { width: parts[2], height: parts[3] }
  }
  return null
}

/** 图表在沙箱 iframe 内，无法读取其文档尺寸，只能从已净化的 SVG 标记解析 viewBox / width / height。 */
function parseSvgNaturalSize(html: string): { width: number; height: number } | null {
  if (!html) return null
  try {
    const doc = new DOMParser().parseFromString(html, 'text/html')
    const svg = doc.querySelector('svg')
    if (!svg) return null
    const box = parseViewBoxSize(svg.getAttribute('viewBox'))
    if (box) return box
    const width = Number.parseFloat(svg.getAttribute('width') ?? '')
    const height = Number.parseFloat(svg.getAttribute('height') ?? '')
    if (Number.isFinite(width) && Number.isFinite(height) && width > 0 && height > 0) {
      return { width, height }
    }
  } catch {
    /* 解析失败时退回渲染尺寸 */
  }
  return null
}

/**
 * 取内容的原生尺寸：SVG 优先用 viewBox（含属性回退解析），图片用 naturalWidth，都拿不到才退回渲染尺寸。
 * 用 `getBoundingClientRect` 当基准会把「已被 CSS 拉伸过的宽度」当成 1 倍，小图会被撑满整屏。
 */
function naturalSize(content: Element): { width: number; height: number } {
  // 按标签名判断而不是 instanceof：查看器可能被嵌到宿主文档、测试环境里，那里的构造器未必是同一个。
  const tag = content.tagName.toLowerCase()
  if (tag === 'svg') {
    const box = (content as SVGSVGElement).viewBox?.baseVal
    if (box && box.width > 0 && box.height > 0) return { width: box.width, height: box.height }
    const parsedBox = parseViewBoxSize(content.getAttribute('viewBox'))
    if (parsedBox) return parsedBox
  }
  if (tag === 'img') {
    const image = content as HTMLImageElement
    if (image.naturalWidth > 0 && image.naturalHeight > 0) {
      return { width: image.naturalWidth, height: image.naturalHeight }
    }
  }
  const rect = content.getBoundingClientRect()
  return { width: rect.width, height: rect.height }
}

/** 重算 100% 基准尺寸：宽度不超过舞台可视宽度，超过则等比缩到装得下。 */
async function measureBase() {
  reset()
  await nextTick()
  const stageElement = stage.value
  if (!stageElement) {
    baseWidth.value = 0
    baseHeight.value = 0
    return
  }
  const availableWidth = Math.max(0, stageElement.clientWidth - 32)
  if (kind.value === 'diagram') {
    // 沙箱 iframe 的文档不可读，改用 srcdoc 中 SVG 的 viewBox 作为 1 倍基准。
    const natural = parseSvgNaturalSize(diagramSrcdoc.value)
    if (!natural) {
      baseWidth.value = 0
      baseHeight.value = 0
      return
    }
    const ratio = availableWidth > 0 ? Math.min(1, availableWidth / natural.width) : 1
    baseWidth.value = natural.width * ratio
    baseHeight.value = natural.height * ratio
    return
  }
  // 图片外层还有 .pcv-canvas 包装，必须拿到真正的 svg / img，否则量到的是被 CSS 拉宽的容器。
  const content = (canvas.value?.querySelector('svg, img') ?? canvas.value?.firstElementChild) as Element | null
  if (!content) {
    baseWidth.value = 0
    baseHeight.value = 0
    return
  }
  const natural = naturalSize(content)
  const ratio = natural.width > 0 && availableWidth > 0 ? Math.min(1, availableWidth / natural.width) : 1
  baseWidth.value = natural.width * ratio
  baseHeight.value = natural.height * ratio
}

function clampOffsets() {
  const stageElement = stage.value
  if (!stageElement) return
  const rect = canvas.value?.getBoundingClientRect()
  const limitX = Math.max(stageElement.clientWidth, rect?.width ?? 0) / 2
  const limitY = Math.max(stageElement.clientHeight, rect?.height ?? 0) / 2
  offsetX.value = Math.min(limitX, Math.max(-limitX, offsetX.value))
  offsetY.value = Math.min(limitY, Math.max(-limitY, offsetY.value))
}

function panBy(dx: number, dy: number) {
  offsetX.value += dx
  offsetY.value += dy
  clampOffsets()
}

function onPointerDown(event: PointerEvent) {
  if (event.pointerType === 'mouse' && event.button !== 0) return
  try {
    stage.value?.setPointerCapture(event.pointerId)
  } catch {
    /* 指针捕获失败时仍可拖动 */
  }
  dragState = {
    pointerId: event.pointerId,
    startX: event.clientX,
    startY: event.clientY,
    originX: offsetX.value,
    originY: offsetY.value
  }
  event.preventDefault()
}

function onPointerMove(event: PointerEvent) {
  const drag = dragState
  if (!drag || drag.pointerId !== event.pointerId) return
  offsetX.value = drag.originX + (event.clientX - drag.startX)
  offsetY.value = drag.originY + (event.clientY - drag.startY)
  clampOffsets()
  event.preventDefault()
}

function endDrag(event: PointerEvent) {
  if (dragState && dragState.pointerId === event.pointerId) dragState = null
}

function onWheel(event: WheelEvent) {
  if (isTable.value) return
  if (!event.ctrlKey && !event.metaKey) return
  event.preventDefault()
  setScale(event.deltaY < 0 ? scale.value * 1.1 : scale.value / 1.1)
  clampOffsets()
}

function setTableScale(next: number) {
  const clamped = Math.min(MAX_TABLE_SCALE, Math.max(MIN_TABLE_SCALE, next))
  tableScale.value = Math.round(clamped * 100) / 100
}

async function onImageLoad() {
  await measureBase()
  fitToScreen()
}

function requestClose() {
  if (!props.open) return
  emit('close')
}

function toggleSource() {
  sourceVisible.value = !sourceVisible.value
  copyState.value = 'idle'
}

async function copySource() {
  if (!props.payload?.source) return
  try {
    await navigator.clipboard.writeText(props.payload.source)
    copyState.value = 'copied'
  } catch {
    copyState.value = 'failed'
  }
  if (copyTimer !== undefined) window.clearTimeout(copyTimer)
  copyTimer = window.setTimeout(() => {
    copyTimer = undefined
    copyState.value = 'idle'
  }, 2200)
}

function onDocumentKeydown(event: KeyboardEvent) {
  if (event.key !== 'Escape' || !props.open) return
  event.preventDefault()
  requestClose()
}

/** 对话框内 Tab 循环，保证外接键盘不会把焦点移到遮罩后的页面（Esc 由 document 监听统一处理）。 */
function onDialogKeydown(event: KeyboardEvent) {
  if (event.key !== 'Tab') return
  const dialogElement = dialog.value
  if (!dialogElement) return
  const focusable = Array.from(dialogElement.querySelectorAll<HTMLElement>(
    'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'
  )).filter(element => element.offsetParent !== null || element === document.activeElement)
  if (focusable.length === 0) return
  const first = focusable[0]
  const last = focusable[focusable.length - 1]
  const active = document.activeElement
  if (event.shiftKey && (active === first || !dialogElement.contains(active))) {
    event.preventDefault()
    last.focus()
  } else if (!event.shiftKey && active === last) {
    event.preventDefault()
    first.focus()
  }
}

function capturePreviousFocus() {
  const active = document.activeElement
  restoreFocus = active instanceof HTMLElement ? active : null
  restoreInnerFocus = null
  // 触发按钮位于预览 iframe 内：先记下 iframe 文档内的焦点元素，关闭后再还原。
  if (restoreFocus && restoreFocus.tagName === 'IFRAME') {
    try {
      const inner = (restoreFocus as HTMLIFrameElement).contentDocument?.activeElement
      if (inner && typeof (inner as HTMLElement).focus === 'function') restoreInnerFocus = inner as HTMLElement
    } catch {
      /* 跨域时无法访问内部焦点，忽略 */
    }
  }
}

function restorePreviousFocus() {
  const target = restoreFocus
  const inner = restoreInnerFocus
  restoreFocus = null
  restoreInnerFocus = null
  try {
    if (target?.isConnected) target.focus({ preventScroll: true })
    if (inner) inner.focus({ preventScroll: true })
  } catch {
    /* 焦点恢复失败不影响关闭 */
  }
}

watch(() => props.open, async open => {
  if (open) {
    if (!wasOpen) {
      wasOpen = true
      capturePreviousFocus()
      bodyOverflow = document.body.style.overflow
      document.body.style.overflow = 'hidden'
      sourceVisible.value = false
      copyState.value = 'idle'
      reset()
    }
    document.addEventListener('keydown', onDocumentKeydown, true)
    await nextTick()
    await measureBase()
    fitToScreen()
    closeButton.value?.focus({ preventScroll: true })
    if (!closeButton.value) dialog.value?.focus({ preventScroll: true })
    return
  }
  document.removeEventListener('keydown', onDocumentKeydown, true)
  if (wasOpen) {
    wasOpen = false
    document.body.style.overflow = bodyOverflow
    await nextTick()
    restorePreviousFocus()
  }
}, { immediate: true })

watch(() => props.payload, async () => {
  reset()
  copyState.value = 'idle'
  sourceVisible.value = false
  if (props.open) {
    await measureBase()
    fitToScreen()
  }
})

onBeforeUnmount(() => {
  document.removeEventListener('keydown', onDocumentKeydown, true)
  if (copyTimer !== undefined) window.clearTimeout(copyTimer)
  if (wasOpen) document.body.style.overflow = bodyOverflow
  dragState = null
})
</script>

<template>
  <Teleport to="body">
    <div
      v-if="open && payload"
      ref="dialog"
      class="preview-content-viewer"
      role="dialog"
      aria-modal="true"
      :aria-label="title"
      tabindex="-1"
      @keydown="onDialogKeydown"
    >
      <div class="pcv-backdrop" aria-hidden="true" @click="requestClose"></div>
      <div class="pcv-top">
        <button ref="closeButton" type="button" class="pcv-button" aria-label="关闭" title="关闭" @click="requestClose">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M18 6 6 18M6 6l12 12" /></svg>
        </button>
        <span class="pcv-title" aria-hidden="true">{{ title }}</span>
        <button
          v-if="kind === 'diagram' && payload.source"
          type="button"
          class="pcv-button"
          :class="{ active: sourceVisible }"
          :aria-expanded="sourceVisible"
          :aria-label="sourceVisible ? '隐藏源码' : '查看源码'"
          :title="sourceVisible ? '隐藏源码' : '查看源码'"
          @click="toggleSource"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m8 7-5 5 5 5M16 7l5 5-5 5M13.5 5l-3 14" /></svg>
        </button>
        <a
          v-else-if="kind === 'image' && safeMediaUrl"
          class="pcv-button"
          :href="safeMediaUrl"
          target="_blank"
          rel="noopener noreferrer"
          aria-label="原图另开"
          title="原图另开"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M14 4h6v6M20 4l-9 9M10 6H5v13h13v-5" /></svg>
        </a>
        <span v-else class="pcv-spacer" aria-hidden="true"></span>
      </div>
      <div class="pcv-body">
        <div v-if="isTable" class="pcv-table-stage">
          <div class="pcv-table-card" :style="tableStyle" v-html="safeHtml"></div>
        </div>
        <div
          v-else
          ref="stage"
          class="pcv-stage"
          @pointerdown="onPointerDown"
          @pointermove="onPointerMove"
          @pointerup="endDrag"
          @pointercancel="endDrag"
          @lostpointercapture="endDrag"
          @wheel="onWheel"
        >
          <div ref="canvas" class="pcv-canvas" :style="canvasStyle">
            <iframe
              v-if="kind === 'diagram' && diagramSrcdoc"
              class="pcv-diagram-frame"
              sandbox=""
              referrerpolicy="no-referrer"
              title="图表内容"
              :srcdoc="diagramSrcdoc"
              :style="diagramFrameStyle"
            ></iframe>
            <img v-else-if="safeMediaUrl" :src="safeMediaUrl" :alt="payload.alt" @load="onImageLoad" />
          </div>
        </div>
        <div v-if="!isTable && sourceVisible && payload.source" class="pcv-source">
          <div class="pcv-source-head">
            <span>图表源码</span>
            <button
              type="button"
              class="pcv-button pcv-dock-button"
              :class="{ 'is-copied': copyState === 'copied', 'is-failed': copyState === 'failed' }"
              :aria-label="copyLabel"
              :title="copyLabel"
              @click="copySource"
            >
              <svg v-if="copyState === 'copied'" viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m5 12.5 4.5 4.5L19 7.5" /></svg>
              <svg v-else-if="copyState === 'failed'" viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="12" r="9" /><path d="M12 8v5M12 16.2h.01" /></svg>
              <svg v-else viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1" /></svg>
            </button>
          </div>
          <pre class="pcv-source-code" tabindex="0">{{ payload.source }}</pre>
        </div>
      </div>
      <div class="pcv-bottom">
        <div v-if="!isTable" class="pcv-controls" role="group" aria-label="缩放图表">
          <button type="button" class="pcv-button pcv-dock-button" aria-label="缩小" title="缩小" @click="zoomOut">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M5 12h14" /></svg>
          </button>
          <span class="pcv-scale" aria-live="polite">{{ scaleLabel }}</span>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="放大" title="放大" @click="zoomIn">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 5v14M5 12h14" /></svg>
          </button>
          <span class="pcv-divider" aria-hidden="true"></span>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="重置" title="重置 (100%)" @click="reset">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 12a9 9 0 1 0 3-6.7L3 8M3 3v5h5" /></svg>
          </button>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="适应屏幕" title="适应屏幕" @click="fitToScreen">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 9V4h5M15 4h5v5M4 15v5h5M15 20h5v-5" /><rect x="8" y="8" width="8" height="8" rx="1" /></svg>
          </button>
        </div>
        <div v-else class="pcv-controls" role="group" aria-label="缩放表格">
          <button type="button" class="pcv-button pcv-dock-button" aria-label="缩小表格字号" title="缩小表格字号" @click="setTableScale(tableScale / 1.15)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M5 12h14" /></svg>
          </button>
          <span class="pcv-scale" aria-live="polite">{{ tableScaleLabel }}</span>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="放大表格字号" title="放大表格字号" @click="setTableScale(tableScale * 1.15)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 5v14M5 12h14" /></svg>
          </button>
          <span class="pcv-divider" aria-hidden="true"></span>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="重置" title="重置字号" @click="setTableScale(1)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 12a9 9 0 1 0 3-6.7L3 8M3 3v5h5" /></svg>
          </button>
        </div>
        <div v-if="!isTable" class="pcv-controls" role="group" aria-label="平移图表">
          <button type="button" class="pcv-button pcv-dock-button" aria-label="向上平移" title="向上平移" @click="panBy(0, -PAN_STEP)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m18 15-6-6-6 6" /></svg>
          </button>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="向下平移" title="向下平移" @click="panBy(0, PAN_STEP)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m6 9 6 6 6-6" /></svg>
          </button>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="向左平移" title="向左平移" @click="panBy(-PAN_STEP, 0)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m15 18-6-6 6-6" /></svg>
          </button>
          <button type="button" class="pcv-button pcv-dock-button" aria-label="向右平移" title="向右平移" @click="panBy(PAN_STEP, 0)">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m9 18 6-6-6-6" /></svg>
          </button>
        </div>
      </div>
    </div>
  </Teleport>
</template>

<style scoped>
.preview-content-viewer {
  position: fixed;
  inset: 0;
  z-index: 2600;
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding:
    calc(8px + env(safe-area-inset-top, 0px))
    calc(8px + env(safe-area-inset-right, 0px))
    calc(8px + env(safe-area-inset-bottom, 0px))
    calc(8px + env(safe-area-inset-left, 0px));
  background: #0d1117;
  color: #f0f3f6;
  font-size: 16px;
  overscroll-behavior: contain;
}

.pcv-backdrop {
  position: absolute;
  inset: 0;
  z-index: 0;
  background: rgba(5, 9, 12, .88);
}

.pcv-top,
.pcv-body,
.pcv-bottom {
  position: relative;
  z-index: 1;
}

.pcv-top {
  display: flex;
  align-items: center;
  gap: 8px;
}

.pcv-title {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-align: center;
  font-size: 16px;
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.pcv-spacer {
  flex: 0 0 auto;
  width: 34px;
}

.pcv-body {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.pcv-stage {
  position: relative;
  flex: 1;
  min-height: 0;
  display: grid;
  place-items: center;
  overflow: hidden;
  padding: 16px;
  border: 1px solid #263039;
  border-radius: 12px;
  background: #fff;
  color: #1f2328;
  touch-action: none;
  user-select: none;
}

.pcv-canvas {
  display: grid;
  place-items: center;
  width: 100%;
  min-width: 0;
  transform-origin: center center;
}

/*
 * 缩放靠改 .pcv-canvas 的宽度重排，内容必须填满它，才能按新尺寸重新光栅化。
 * 图表由 sandbox="" 的 iframe 承载（图内样式只存在其隔离文档里），高度由 diagramFrameStyle 等比给出；
 * iframe 不拦截指针，拖拽与 Ctrl+滚轮仍由舞台统一处理。
 */
.pcv-canvas :deep(img) {
  display: block;
  width: 100%;
  max-width: none !important;
  height: auto;
}

.pcv-diagram-frame {
  display: block;
  width: 100%;
  min-height: 120px;
  border: 0;
  background: transparent;
  pointer-events: none;
}

.pcv-table-stage {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 0;
  border: 1px solid #263039;
  border-radius: 12px;
  background: #fff;
  color: #1f2328;
  -webkit-overflow-scrolling: touch;
  overscroll-behavior: contain;
}

.pcv-table-card {
  display: inline-block;
  min-width: 100%;
  padding: 12px 16px 16px;
  font-size: calc(14px * var(--pcv-table-scale, 1));
  line-height: 1.6;
}

.pcv-table-card :deep(table) {
  border-collapse: collapse;
  min-width: 100%;
}

.pcv-table-card :deep(th),
.pcv-table-card :deep(td) {
  max-width: 42ch;
  padding: 8px 12px;
  border: 1px solid #d0d7de;
  overflow-wrap: anywhere;
  text-align: left;
  vertical-align: top;
}

.pcv-table-card :deep(thead th) {
  position: sticky;
  top: 0;
  z-index: 1;
  background: #f6f8fa;
  font-weight: 650;
}

.pcv-table-card :deep(tr:nth-child(even) td) {
  background: #fbfcfd;
}

.pcv-button {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 34px;
  height: 34px;
  padding: 0;
  border: 1px solid #303a45;
  border-radius: 9px;
  background: rgba(26, 34, 43, .92);
  color: #cdd9e5;
  text-decoration: none;
  cursor: pointer;
  transition: background-color .14s ease, border-color .14s ease, color .14s ease;
}

.pcv-button svg {
  display: block;
  width: 15px;
  height: 15px;
  stroke: currentColor;
  stroke-width: 1.85;
  stroke-linecap: round;
  stroke-linejoin: round;
}

.pcv-button:hover {
  background: #24303c;
  border-color: #465667;
  color: #f0f6fc;
}

.pcv-button.active {
  background: rgba(11, 107, 95, .28);
  border-color: #2f8f83;
  color: #7ee787;
}

.pcv-button.is-copied {
  border-color: #2ea043;
  color: #7ee787;
}

.pcv-button.is-failed {
  border-color: #da3633;
  color: #ff7b72;
}

.pcv-button:active {
  background: #2c3947;
}

.pcv-button:focus-visible {
  outline: 2px solid #79c0ff;
  outline-offset: 2px;
}

.pcv-dock-button {
  width: 30px;
  height: 30px;
  border-color: transparent;
  border-radius: 7px;
  background: transparent;
}

.pcv-dock-button:hover {
  background: rgba(255, 255, 255, .1);
  border-color: transparent;
}

.pcv-dock-button:active {
  background: rgba(255, 255, 255, .16);
}

.pcv-bottom {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: center;
  gap: 8px;
}

.pcv-controls {
  display: inline-flex;
  flex-wrap: nowrap;
  align-items: center;
  justify-content: center;
  gap: 2px;
  padding: 3px;
  border: 1px solid #2b3642;
  border-radius: 10px;
  background: rgba(22, 27, 34, .88);
  backdrop-filter: blur(8px);
}

.pcv-divider {
  width: 1px;
  height: 16px;
  margin: 0 3px;
  background: #2f3b47;
}

.pcv-scale {
  min-width: 3.4em;
  padding: 0 4px;
  text-align: center;
  color: #adbac7;
  font-size: 12px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.pcv-source {
  display: flex;
  flex: 0 1 auto;
  flex-direction: column;
  min-height: 0;
  max-height: 40vh;
  max-height: 40dvh;
  overflow: hidden;
  border: 1px solid #263039;
  border-radius: 12px;
  background: #161b22;
}

.pcv-source-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 10px;
  border-bottom: 1px solid #263039;
  color: #cdd9e5;
  font-size: 13px;
  font-weight: 600;
}

@media (pointer: coarse) {
  .pcv-spacer {
    width: var(--ctrl-btn-icon, 44px);
  }

  .pcv-button {
    width: var(--ctrl-btn-icon, 44px);
    height: var(--ctrl-btn-icon, 44px);
    min-width: var(--ctrl-btn-icon, 44px);
    min-height: var(--ctrl-btn-icon, 44px);
  }

  .pcv-dock-button {
    width: var(--ctrl-btn-icon, 44px);
    height: var(--ctrl-btn-icon, 44px);
    min-width: var(--ctrl-btn-icon, 44px);
    min-height: var(--ctrl-btn-icon, 44px);
  }
}

.pcv-source-code {
  flex: 1 1 auto;
  min-height: 0;
  margin: 0;
  padding: 12px;
  overflow: auto;
  color: #e6edf3;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 13px;
  line-height: 1.6;
  white-space: pre;
  user-select: text;
  -webkit-overflow-scrolling: touch;
}

@media (prefers-reduced-motion: reduce) {
  .pcv-canvas {
    transition: none;
  }
}
</style>
