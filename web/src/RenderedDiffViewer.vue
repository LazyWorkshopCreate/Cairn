<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import PreviewContentViewer from './preview/PreviewContentViewer.vue'
import { releasePreviewDocument, type PreviewContentPayload } from './preview/documentEnhancer'
import { applyPreviewEnhancements } from './preview/renderPreviewEnhancements'
import { hasRelativeHistoricalAssets, highlightDiffBlocksInFrame, scrollToDiffBlock } from './preview/diffBlockLayer'
import { PREVIEW_SANDBOX, renderPreviewHtml } from './desktop/preview'
import { isDesktopShell } from './platform'
import { historicalPreviewUrl, type BlockDiff } from './revisions'
import { useFullscreen } from './fullscreen'

const props = withDefaults(
  defineProps<{
    workspaceId: string
    nodeId: string
    nodeKind: number
    baseRevisionId: string
    baseNumber: number
    targetRevisionId: string
    targetNumber: number
    blockDiffs: BlockDiff[]
    baseText?: string
    targetText?: string
    theme?: 'light' | 'dark'
    wide?: boolean
    compact?: boolean
    offline?: boolean
  }>(),
  {
    baseText: '',
    targetText: '',
    theme: 'light',
    wide: false,
    compact: false,
    offline: false,
  },
)

const baseFrame = ref<HTMLIFrameElement | null>(null)
const targetFrame = ref<HTMLIFrameElement | null>(null)
const compactSide = ref<'base' | 'target'>('target')
const outlineOpen = ref(false)
const activeDiffIndex = ref(-1)
const showAssetCaveat = ref(false)
const contentViewer = ref<PreviewContentPayload | null>(null)
const { isFullscreen, toggleFullscreen } = useFullscreen({ canEscape: () => !contentViewer.value })
const shell = isDesktopShell()

const baseSrc = computed(() =>
  shell
    ? undefined
    : historicalPreviewUrl(props.workspaceId, props.nodeId, props.baseRevisionId, props.theme, props.wide),
)
const targetSrc = computed(() =>
  shell
    ? undefined
    : historicalPreviewUrl(props.workspaceId, props.nodeId, props.targetRevisionId, props.theme, props.wide),
)

const desktopBaseHtml = computed(() =>
  shell ? renderPreviewHtml(props.baseText, props.nodeKind, props.theme, '', undefined, props.wide) : undefined,
)
const desktopTargetHtml = computed(() =>
  shell ? renderPreviewHtml(props.targetText, props.nodeKind, props.theme, '', undefined, props.wide) : undefined,
)

const baseKey = computed(() =>
  `${props.baseRevisionId}:${props.theme}:${props.wide}:${desktopBaseHtml.value ?? ''}`,
)
const targetKey = computed(() =>
  `${props.targetRevisionId}:${props.theme}:${props.wide}:${desktopTargetHtml.value ?? ''}`,
)

function bindImageErrorCheck(doc: Document | null | undefined): void {
  if (!doc) return
  if (hasRelativeHistoricalAssets(doc)) {
    showAssetCaveat.value = true
  }
  doc.querySelectorAll('img').forEach(img => {
    img.addEventListener('error', () => {
      showAssetCaveat.value = true
    })
  })
}

async function onFrameLoad(side: 'base' | 'target', event: Event): Promise<void> {
  const frame = event.target as HTMLIFrameElement
  const expected = side === 'base' ? baseFrame : targetFrame
  await applyPreviewEnhancements(frame, {
    isMarkdown: props.nodeKind === 1,
    onOpenContent: payload => {
      contentViewer.value = payload
    },
  })
  if (!frame.isConnected || expected.value !== frame) return
  highlightDiffBlocksInFrame(frame, side, props.blockDiffs)
  bindImageErrorCheck(frame.contentDocument)
}

function jumpToDiff(index: number): void {
  const item = props.blockDiffs[index]
  if (!item) return
  activeDiffIndex.value = index
  if (props.compact) {
    compactSide.value = item.targetBlockKey ? 'target' : 'base'
  }
  scrollToDiffBlock(baseFrame.value, item.baseBlockKey)
  scrollToDiffBlock(targetFrame.value, item.targetBlockKey)
}

function changeLabel(type: BlockDiff['changeType']): string {
  return type === 'added' ? '新增' : type === 'removed' ? '删除' : '修改'
}

watch(
  () => [props.baseRevisionId, props.targetRevisionId],
  () => {
    showAssetCaveat.value = false
    activeDiffIndex.value = -1
  },
)

watch(
  () => props.blockDiffs,
  diffs => {
    highlightDiffBlocksInFrame(baseFrame.value, 'base', diffs)
    highlightDiffBlocksInFrame(targetFrame.value, 'target', diffs)
  },
)

for (const frame of [baseFrame, targetFrame]) {
  watch(frame, (_, previous) => releasePreviewDocument(previous), { flush: 'sync' })
}

onBeforeUnmount(() => {
  releasePreviewDocument(baseFrame.value)
  releasePreviewDocument(targetFrame.value)
  contentViewer.value = null
})
</script>

<template>
  <div class="rendered-diff-viewer" :class="{ 'is-fullscreen': isFullscreen }">
    <div v-if="showAssetCaveat" class="historical-asset-banner" role="note">
      历史文档中的相对图片与附件链接按工作空间当前最新资源解析；若配图曾被替换或删除，画面可能与当年略有差异。
    </div>

    <div class="rendered-diff-bar" role="toolbar" aria-label="渲染对比控制">
      <div v-if="compact" class="compact-side-switch" role="tablist" aria-label="渲染对比版本切换">
        <button
          type="button"
          role="tab"
          :aria-selected="compactSide === 'base'"
          class="diff-version-pill"
          :class="{ active: compactSide === 'base' }"
          :aria-label="`基准 v${baseNumber}`"
          :title="`基准预览 v${baseNumber}`"
          @click="compactSide = 'base'"
        >
          基准 v{{ baseNumber }}
        </button>
        <button
          type="button"
          role="tab"
          :aria-selected="compactSide === 'target'"
          class="diff-version-pill"
          :class="{ active: compactSide === 'target' }"
          :aria-label="`目标 v${targetNumber}`"
          :title="`目标预览 v${targetNumber}`"
          @click="compactSide = 'target'"
        >
          目标 v{{ targetNumber }}
        </button>
      </div>
      <div v-else class="desktop-side-captions">
        <span class="caption-pill caption-base">基准预览 v{{ baseNumber }}</span>
        <span class="caption-pill caption-target">目标预览 v{{ targetNumber }}</span>
      </div>

      <div class="rendered-diff-controls">
        <button
          v-if="blockDiffs.length"
          type="button"
          class="diff-icon-btn"
          :class="{ active: outlineOpen }"
          :aria-expanded="outlineOpen"
          :aria-label="`变更大纲 (${blockDiffs.length})`"
          :title="outlineOpen ? `收起变更大纲 (${blockDiffs.length})` : `变更大纲 (${blockDiffs.length})`"
          @click="outlineOpen = !outlineOpen"
        >
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M9 6h11M9 12h11M9 18h11M4 6h.01M4 12h.01M4 18h.01" /></svg>
        </button>
        <span v-else class="no-blocks-hint">无可跳转的段落差异</span>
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

    <div class="rendered-diff-body">
      <aside v-if="outlineOpen && blockDiffs.length" class="block-diff-outline" aria-label="变更大纲导航">
        <button
          v-for="(item, index) in blockDiffs"
          :key="`${item.changeType}:${item.baseBlockKey ?? ''}:${item.targetBlockKey ?? ''}:${index}`"
          type="button"
          class="outline-item"
          :class="[`kind-${item.changeType}`, { active: activeDiffIndex === index }]"
          @click="jumpToDiff(index)"
        >
          <span class="outline-tag">{{ changeLabel(item.changeType) }}</span>
          <span class="outline-label">{{ item.label }}</span>
        </button>
      </aside>

      <div class="rendered-panes" :class="{ 'is-compact': compact }">
        <div v-show="!compact || compactSide === 'base'" class="rendered-pane">
          <iframe
            :key="baseKey"
            ref="baseFrame"
            :src="baseSrc"
            :srcdoc="desktopBaseHtml"
            :title="`历史版本 v${baseNumber} 渲染预览`"
            :sandbox="PREVIEW_SANDBOX"
            @load="event => void onFrameLoad('base', event)"
          />
        </div>
        <div v-show="!compact || compactSide === 'target'" class="rendered-pane">
          <iframe
            :key="targetKey"
            ref="targetFrame"
            :src="targetSrc"
            :srcdoc="desktopTargetHtml"
            :title="`历史版本 v${targetNumber} 渲染预览`"
            :sandbox="PREVIEW_SANDBOX"
            @load="event => void onFrameLoad('target', event)"
          />
        </div>
      </div>
    </div>

    <PreviewContentViewer :open="!!contentViewer" :payload="contentViewer" @close="contentViewer = null" />
  </div>
</template>

<style scoped>
.rendered-diff-viewer {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 280px;
  border: 1px solid var(--line, #d9e2df);
  border-radius: 8px;
  overflow: hidden;
  background: #fff;
}
.rendered-diff-viewer.is-fullscreen {
  position: fixed;
  inset: 0;
  z-index: 2200;
  width: 100vw;
  height: 100dvh;
  border: 0;
  border-radius: 0;
}
.historical-asset-banner {
  flex: none;
  padding: 8px 12px;
  background: #fff8e6;
  border-bottom: 1px solid #eed595;
  color: #6b4e08;
  font-size: 12px;
  line-height: 1.5;
}
.rendered-diff-bar {
  flex: none;
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  padding: 6px 10px;
  border-bottom: 1px solid var(--line, #d9e2df);
  background: #f6f9f8;
}
.desktop-side-captions {
  display: flex;
  align-items: center;
  gap: 10px;
  font-size: 12px;
}
.caption-pill {
  padding: 2px 10px;
  border-radius: 999px;
  font-weight: 600;
}
.caption-base { background: #fcebeb; color: #8a1f1f; }
.caption-target { background: #e8f5ee; color: #165e3b; }
.compact-side-switch,
.rendered-diff-controls {
  display: inline-flex;
  align-items: center;
  gap: 4px;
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
.no-blocks-hint { font-size: 12px; color: #5b716b; }
.rendered-diff-body {
  flex: 1 1 auto;
  display: flex;
  min-height: 0;
}
.block-diff-outline {
  width: 240px;
  flex: none;
  overflow-y: auto;
  border-right: 1px solid var(--line, #d9e2df);
  background: #fbfdfc;
  padding: 8px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.outline-item {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  padding: 7px 8px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  text-align: left;
  font-size: 12px;
  color: #18332d;
  cursor: pointer;
}
.outline-item:hover { background: #eef4f1; }
.outline-item.active {
  border-color: #0969da;
  background: #eaf3ff;
}
.outline-tag {
  flex: none;
  padding: 1px 6px;
  border-radius: 4px;
  font-size: 11px;
  font-weight: 600;
}
.outline-item.kind-added .outline-tag { background: #dafbe1; color: #1a7f37; }
.outline-item.kind-removed .outline-tag { background: #ffebe9; color: #cf222e; }
.outline-item.kind-modified .outline-tag { background: #fff8c5; color: #9a6700; }
.outline-label {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.rendered-panes {
  flex: 1 1 auto;
  display: grid;
  grid-template-columns: 1fr 1fr;
  min-height: 0;
}
.rendered-panes.is-compact {
  grid-template-columns: 1fr;
}
.rendered-pane {
  min-height: 0;
  border-right: 1px solid var(--line, #d9e2df);
}
.rendered-pane:last-child { border-right: 0; }
.rendered-pane iframe {
  width: 100%;
  height: 100%;
  min-height: 240px;
  border: 0;
  background: #fff;
}
@media (max-width: 760px) {
  .rendered-diff-body { flex-direction: column; }
  .block-diff-outline { width: 100%; max-height: 160px; border-right: 0; border-bottom: 1px solid var(--line, #d9e2df); }
  .diff-icon-btn { width: var(--ctrl-btn-icon, 44px); height: var(--ctrl-btn-icon, 44px); }
}
.diff-version-pill {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-height: var(--ctrl-btn-icon, 44px);
  padding: 0 12px;
  border: 1px solid #c9d6d2;
  border-radius: 999px;
  background: #fff;
  color: #18332d;
  font-size: 13px;
  font-weight: 600;
  cursor: pointer;
}
.diff-version-pill.active {
  border-color: var(--accent, #0b6b5f);
  background: var(--accent-soft, #e8f5ee);
  color: var(--accent, #0b6b5f);
}
[data-layout="compact"] .diff-icon-btn {
  width: var(--ctrl-btn-icon, 44px);
  height: var(--ctrl-btn-icon, 44px);
}
</style>
