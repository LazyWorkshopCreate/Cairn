<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { formatBytes, formatDeltaBytes, readRevisionBlobUrl } from './revisions'
import { useFullscreen } from './fullscreen'

const props = withDefaults(
  defineProps<{
    workspaceId: string
    baseRevisionId: string
    baseNumber: number
    baseLength: number
    targetRevisionId: string
    targetNumber: number
    targetLength: number
    alt?: string
    compact?: boolean
  }>(),
  {
    alt: '图片对比',
    compact: false,
  },
)

const mode = ref<'side' | 'swipe' | 'onion'>(props.compact ? 'swipe' : 'side')
const swipePercent = ref(50)
const onionOpacity = ref(50)
const baseUrl = ref('')
const targetUrl = ref('')
const baseDimensions = ref<{ w: number; h: number } | null>(null)
const targetDimensions = ref<{ w: number; h: number } | null>(null)
const loading = ref(false)
const error = ref('')
const { isFullscreen, toggleFullscreen } = useFullscreen()

let loadSeq = 0

function revokeUrls(): void {
  if (baseUrl.value) URL.revokeObjectURL(baseUrl.value)
  if (targetUrl.value) URL.revokeObjectURL(targetUrl.value)
  baseUrl.value = ''
  targetUrl.value = ''
}

async function loadImages(): Promise<void> {
  const seq = ++loadSeq
  revokeUrls()
  baseDimensions.value = null
  targetDimensions.value = null
  loading.value = true
  error.value = ''
  try {
    const [bUrl, tUrl] = await Promise.all([
      readRevisionBlobUrl(props.workspaceId, props.baseRevisionId),
      props.baseRevisionId === props.targetRevisionId
        ? Promise.resolve('')
        : readRevisionBlobUrl(props.workspaceId, props.targetRevisionId),
    ])
    if (seq !== loadSeq) {
      URL.revokeObjectURL(bUrl)
      if (tUrl) URL.revokeObjectURL(tUrl)
      return
    }
    baseUrl.value = bUrl
    targetUrl.value = tUrl || bUrl
  } catch (cause) {
    if (seq === loadSeq) {
      error.value = cause instanceof Error ? cause.message : '无法加载历史图片。'
    }
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

function recordSize(side: 'base' | 'target', event: Event): void {
  const img = event.target as HTMLImageElement
  const dims = { w: img.naturalWidth, h: img.naturalHeight }
  if (side === 'base') baseDimensions.value = dims
  else targetDimensions.value = dims
}

watch(() => [props.workspaceId, props.baseRevisionId, props.targetRevisionId], () => {
  void loadImages()
}, { immediate: true })

onBeforeUnmount(() => {
  loadSeq++
  revokeUrls()
})
</script>

<template>
  <div class="image-diff-viewer" :class="{ 'is-fullscreen': isFullscreen }">
    <div class="image-diff-toolbar" role="toolbar" aria-label="图片对比模式">
      <div class="image-mode-buttons" role="group" aria-label="图片对比视图">
        <button
          v-if="!compact"
          type="button"
          class="diff-icon-btn"
          :class="{ active: mode === 'side' }"
          :aria-pressed="mode === 'side'"
          aria-label="并排对比"
          title="并排对比"
          @click="mode = 'side'"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2" /><path d="M12 4v16" /></svg>
        </button>
        <button
          type="button"
          class="diff-icon-btn"
          :class="{ active: mode === 'swipe' }"
          :aria-pressed="mode === 'swipe'"
          aria-label="卷帘对比"
          title="卷帘对比"
          @click="mode = 'swipe'"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="5" width="18" height="14" rx="2" /><path d="M12 3v18M9 12H6m12 0h-3" /></svg>
        </button>
        <button
          type="button"
          class="diff-icon-btn"
          :class="{ active: mode === 'onion' }"
          :aria-pressed="mode === 'onion'"
          aria-label="洋葱皮透明度"
          title="洋葱皮透明度"
          @click="mode = 'onion'"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="4" y="4" width="11" height="11" rx="2" /><rect x="9" y="9" width="11" height="11" rx="2" /></svg>
        </button>
      </div>
      <div class="image-diff-right">
        <div class="image-diff-stats">
          <span>v{{ baseNumber }}: {{ baseDimensions ? `${baseDimensions.w}×${baseDimensions.h}` : '…' }} · {{ formatBytes(baseLength) }}</span>
          <span>v{{ targetNumber }}: {{ targetDimensions ? `${targetDimensions.w}×${targetDimensions.h}` : '…' }} · {{ formatBytes(targetLength) }} ({{ formatDeltaBytes(targetLength - baseLength) }})</span>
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

    <div v-if="error" class="status-banner error" role="alert">{{ error }}</div>
    <div v-else-if="loading" class="image-diff-loading" role="status">正在加载图片版本…</div>

    <div v-else-if="baseUrl && targetUrl" class="image-diff-stage">
      <div v-if="mode === 'side'" class="image-side-grid">
        <figure class="image-card">
          <figcaption>基准 v{{ baseNumber }}</figcaption>
          <img :src="baseUrl" :alt="`${alt} 基准 v${baseNumber}`" @load="e => recordSize('base', e)" />
        </figure>
        <figure class="image-card">
          <figcaption>目标 v{{ targetNumber }}</figcaption>
          <img :src="targetUrl" :alt="`${alt} 目标 v${targetNumber}`" @load="e => recordSize('target', e)" />
        </figure>
      </div>

      <div v-else-if="mode === 'swipe'" class="image-overlay-wrap">
        <div class="image-swipe-stage">
          <img class="layer-target" :src="targetUrl" :alt="`${alt} 目标 v${targetNumber}`" @load="e => recordSize('target', e)" />
          <div class="layer-base-clip" :style="{ clipPath: `inset(0 ${100 - swipePercent}% 0 0)` }">
            <img class="layer-base" :src="baseUrl" :alt="`${alt} 基准 v${baseNumber}`" @load="e => recordSize('base', e)" />
          </div>
          <div class="swipe-divider" :style="{ left: `${swipePercent}%` }" aria-hidden="true" />
        </div>
        <label class="slider-control">
          <span>卷帘分割：{{ swipePercent }}%（左：v{{ baseNumber }} / 右：v{{ targetNumber }}）</span>
          <input v-model.number="swipePercent" type="range" min="0" max="100" aria-label="调整卷帘对比位置" />
        </label>
      </div>

      <div v-else class="image-overlay-wrap">
        <div class="image-onion-stage">
          <img class="layer-base" :src="baseUrl" :alt="`${alt} 基准 v${baseNumber}`" @load="e => recordSize('base', e)" />
          <img
            class="layer-onion-top"
            :src="targetUrl"
            :alt="`${alt} 目标 v${targetNumber}`"
            :style="{ opacity: onionOpacity / 100 }"
            @load="e => recordSize('target', e)"
          />
        </div>
        <label class="slider-control">
          <span>目标版本透明度：{{ onionOpacity }}%</span>
          <input v-model.number="onionOpacity" type="range" min="0" max="100" aria-label="调整洋葱皮透明度" />
        </label>
      </div>
    </div>
  </div>
</template>

<style scoped>
.image-diff-viewer {
  display: flex;
  flex-direction: column;
  gap: 10px;
  border: 1px solid var(--line, #d9e2df);
  border-radius: 8px;
  padding: 10px 12px;
  background: #fff;
}
.image-diff-viewer.is-fullscreen {
  position: fixed;
  inset: 0;
  z-index: 2200;
  width: 100vw;
  height: 100dvh;
  border: 0;
  border-radius: 0;
  overflow: auto;
  box-sizing: border-box;
}
.image-diff-toolbar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.image-mode-buttons { display: inline-flex; flex-wrap: wrap; gap: 4px; }
.image-diff-right { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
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
.diff-icon-btn:hover,
.diff-icon-btn.active {
  background: #eaf3ee;
  color: var(--accent, #0b6b5f);
}
.diff-icon-btn:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; }
.diff-icon-btn svg {
  width: 15px;
  height: 15px;
  stroke: currentColor;
  stroke-width: 1.8;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.image-diff-stats {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  font-size: 12px;
  color: #5b716b;
}
.image-side-grid {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 12px;
}
.image-card {
  margin: 0;
  border: 1px solid var(--line, #d9e2df);
  border-radius: 6px;
  padding: 8px;
  background: #f8faf9;
  text-align: center;
}
.image-card figcaption {
  margin-bottom: 6px;
  font-size: 12px;
  font-weight: 600;
  color: #384a45;
}
.image-card img { max-width: 100%; max-height: 460px; object-fit: contain; }
.image-diff-viewer.is-fullscreen .image-card img,
.image-diff-viewer.is-fullscreen .image-swipe-stage img,
.image-diff-viewer.is-fullscreen .image-onion-stage img {
  max-height: calc(100dvh - 150px);
}
.image-overlay-wrap {
  display: flex;
  flex-direction: column;
  gap: 10px;
  align-items: center;
}
.image-swipe-stage,
.image-onion-stage {
  position: relative;
  display: inline-block;
  max-width: 100%;
  background: repeating-conic-gradient(#eef2f1 0% 25%, #fff 0% 50%) 50% / 16px 16px;
  border: 1px solid var(--line, #d9e2df);
  border-radius: 6px;
  overflow: hidden;
}
.image-swipe-stage img,
.image-onion-stage img {
  display: block;
  max-width: 100%;
  max-height: 460px;
}
.layer-base-clip {
  position: absolute;
  inset: 0;
}
.layer-onion-top {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  object-fit: contain;
}
.swipe-divider {
  position: absolute;
  top: 0;
  bottom: 0;
  width: 2px;
  background: #0969da;
  box-shadow: 0 0 0 1px #fff;
  pointer-events: none;
}
.slider-control {
  display: flex;
  flex-direction: column;
  gap: 4px;
  width: min(100%, 420px);
  font-size: 12px;
  color: #384a45;
}
.slider-control input[type='range'] {
  width: 100%;
  min-height: 36px;
}
@media (max-width: 760px) {
  .image-side-grid { grid-template-columns: 1fr; }
  .diff-icon-btn { width: var(--ctrl-btn-icon, 44px); height: var(--ctrl-btn-icon, 44px); }
  .slider-control input[type='range'] { min-height: var(--ctrl-h, 44px); }
}
[data-layout="compact"] .diff-icon-btn {
  width: var(--ctrl-btn-icon, 44px);
  height: var(--ctrl-btn-icon, 44px);
}
[data-layout="compact"] .slider-control input[type='range'] { min-height: var(--ctrl-h, 44px); }
</style>
