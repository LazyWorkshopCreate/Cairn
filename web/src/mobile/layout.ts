import { reactive } from 'vue'

/**
 * 手机端布局状态。
 *
 * 布局等级只由视口宽度、可用高度和输入方式决定，不使用 User-Agent：
 * - compact：单列 + 底部导航，手机端验收目标；
 * - medium：761～1023px，可保留桌面双栏的增强布局；
 * - wide：≥1024px，保留桌面三栏。
 *
 * 软键盘通过 VisualViewport 渐进增强识别：识别不到时退回传统视口高度，
 * 不把实验性 VirtualKeyboard API 作为唯一依据。
 */
export type LayoutLevel = 'compact' | 'medium' | 'wide'

export interface LayoutSnapshot {
  level: LayoutLevel
  width: number
  height: number
  keyboardOpen: boolean
  coarsePointer: boolean
}

const COMPACT_MAX_WIDTH = 760
const MEDIUM_MAX_WIDTH = 1024
const KEYBOARD_SHRINK_THRESHOLD = 140

const coarsePointerQuery = typeof window !== 'undefined' && window.matchMedia
  ? window.matchMedia('(pointer: coarse)')
  : null

function readCoarsePointer() {
  return coarsePointerQuery?.matches ?? false
}

export function resolveLayoutLevel(width: number, height: number, coarsePointer: boolean): LayoutLevel {
  // 与 style.css 既有的 max-width:760px 断点对齐：760px 走手机外壳。
  if (width <= COMPACT_MAX_WIDTH) return 'compact'
  if (width < MEDIUM_MAX_WIDTH) {
    // 横屏手机 / 小高度触控设备不能只按宽度套用桌面三栏。
    return coarsePointer && height < 520 ? 'compact' : 'medium'
  }
  return 'wide'
}

function initialSnapshot(): LayoutSnapshot {
  if (typeof window === 'undefined') {
    return { level: 'wide', width: 0, height: 0, keyboardOpen: false, coarsePointer: false }
  }
  const width = window.innerWidth
  const height = window.innerHeight
  const coarsePointer = readCoarsePointer()
  return {
    level: resolveLayoutLevel(width, height, coarsePointer),
    width,
    height,
    keyboardOpen: false,
    coarsePointer
  }
}

export const layoutState = reactive<LayoutSnapshot>(initialSnapshot())

let tracking = false
let stableLayoutHeight = typeof window === 'undefined' ? 0 : window.innerHeight
let pendingFrame = 0

function applyLayoutAttributes() {
  document.documentElement.dataset.layout = layoutState.level
}

function syncAppHeight() {
  // 键盘收起时让 CSS 回退到 100dvh（跟随浏览器动态视口）；
  // 键盘弹起时才用 VisualViewport 高度覆盖，避免编辑区被键盘遮挡。
  if (layoutState.keyboardOpen) {
    const visualHeight = window.visualViewport?.height ?? window.innerHeight
    document.documentElement.style.setProperty('--app-height', `${Math.round(visualHeight)}px`)
  } else {
    document.documentElement.style.removeProperty('--app-height')
  }
  document.documentElement.classList.toggle('keyboard-open', layoutState.keyboardOpen)
}

function isEditableFocused(): boolean {
  if (typeof document === 'undefined') return false
  const active = document.activeElement as HTMLElement | null
  if (!active) return false
  const tag = active.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || active.isContentEditable
}

function updateKeyboardState() {
  if (!layoutState.coarsePointer || !isEditableFocused()) {
    layoutState.keyboardOpen = false
    return
  }
  const visualHeight = window.visualViewport?.height ?? window.innerHeight
  const shrink = stableLayoutHeight - visualHeight
  layoutState.keyboardOpen = shrink > KEYBOARD_SHRINK_THRESHOLD
}

function readViewport() {
  const width = window.innerWidth
  const height = window.innerHeight
  const coarsePointer = readCoarsePointer()
  const previousWidth = layoutState.width
  const orientationChanged = Math.abs(width - previousWidth) > 40
  if (!coarsePointer || !isEditableFocused()) {
    stableLayoutHeight = height
  } else {
    stableLayoutHeight = orientationChanged || !previousWidth
      ? height
      : Math.max(stableLayoutHeight, height)
  }
  layoutState.width = width
  layoutState.height = height
  layoutState.coarsePointer = coarsePointer
  layoutState.level = resolveLayoutLevel(
    width,
    coarsePointer && isEditableFocused() ? stableLayoutHeight : height,
    coarsePointer,
  )
  applyLayoutAttributes()
  updateKeyboardState()
  syncAppHeight()
}

function scheduleRead() {
  if (pendingFrame) return
  pendingFrame = window.requestAnimationFrame(() => {
    pendingFrame = 0
    readViewport()
  })
}

function onVisualViewportResize() {
  if (!layoutState.coarsePointer) return
  updateKeyboardState()
  syncAppHeight()
}

function onOrientationChange() {
  // 旋转后先按新高度重置基准，避免把旋转误判成键盘弹起。
  stableLayoutHeight = window.innerHeight
  layoutState.keyboardOpen = false
  scheduleRead()
}

function onVisibilityChange() {
  if (!document.hidden) scheduleRead()
}

/** 在 App 根组件挂载时调用一次；重复调用安全。 */
export function startLayoutTracking() {
  if (tracking || typeof window === 'undefined') return
  tracking = true
  readViewport()
  coarsePointerQuery?.addEventListener?.('change', scheduleRead)
  window.addEventListener('resize', scheduleRead, { passive: true })
  window.addEventListener('orientationchange', onOrientationChange)
  document.addEventListener('visibilitychange', onVisibilityChange)
  document.addEventListener('focusout', scheduleRead)
  window.visualViewport?.addEventListener('resize', onVisualViewportResize)
  window.visualViewport?.addEventListener('scroll', onVisualViewportResize)
}

export function stopLayoutTracking() {
  if (!tracking) return
  tracking = false
  coarsePointerQuery?.removeEventListener?.('change', scheduleRead)
  window.removeEventListener('resize', scheduleRead)
  window.removeEventListener('orientationchange', onOrientationChange)
  document.removeEventListener('visibilitychange', onVisibilityChange)
  document.removeEventListener('focusout', scheduleRead)
  window.visualViewport?.removeEventListener('resize', onVisualViewportResize)
  window.visualViewport?.removeEventListener('scroll', onVisualViewportResize)
  if (pendingFrame) window.cancelAnimationFrame(pendingFrame)
  pendingFrame = 0
}

export function isCompactLayout() {
  return layoutState.level === 'compact'
}
