import { computed, getCurrentScope, onScopeDispose, readonly, ref, watch } from 'vue'

export const SIDEBAR_DEFAULT_WIDTH = 220
export const SIDEBAR_MIN_WIDTH = 180
export const SIDEBAR_MAX_WIDTH = 480
export const SIDEBAR_RESERVE_WIDTH = 380
export const SIDEBAR_KEYBOARD_STEP = 16

export interface SidebarResizeOptions {
  storageKey: string
  defaultWidth?: number | ((viewport: number) => number)
  minWidth?: number
  maxWidth?: number
  reserveWidth?: number
  step?: number
  disabled?: () => boolean
}

let activeResizeCount = 0

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value))
}

function resolveStorage(): Storage | null {
  try {
    const candidate = typeof window !== 'undefined' && window.localStorage
      ? window.localStorage
      : typeof globalThis !== 'undefined' && 'localStorage' in globalThis
        ? globalThis.localStorage
        : null
    if (candidate && typeof candidate.getItem === 'function' && typeof candidate.setItem === 'function') {
      return candidate
    }
  } catch {
    // Ignore storage access errors (private mode / sandboxed iframe).
  }
  return null
}

function readStoredWidth(key: string): number | null {
  const storage = resolveStorage()
  if (!storage) return null
  try {
    const raw = storage.getItem(key)
    if (!raw) return null
    const parsed = Number(raw)
    return Number.isFinite(parsed) && parsed > 0 ? Math.round(parsed) : null
  } catch {
    return null
  }
}

function writeStoredWidth(key: string, value: number) {
  const storage = resolveStorage()
  if (!storage) return
  try {
    storage.setItem(key, String(Math.round(value)))
  } catch {
    // Ignore storage errors (private mode / quota).
  }
}

function setBodyResizing(active: boolean) {
  if (typeof document === 'undefined' || !document.body) return
  if (active) {
    activeResizeCount += 1
    document.body.classList.add('sidebar-resizing')
  } else {
    activeResizeCount = Math.max(0, activeResizeCount - 1)
    if (activeResizeCount === 0) {
      document.body.classList.remove('sidebar-resizing')
    }
  }
}

export function useSidebarResize(options: SidebarResizeOptions) {
  const defaultWidth = options.defaultWidth ?? SIDEBAR_DEFAULT_WIDTH
  const minWidth = options.minWidth ?? SIDEBAR_MIN_WIDTH
  const maxCeiling = options.maxWidth ?? SIDEBAR_MAX_WIDTH
  const reserveWidth = options.reserveWidth ?? SIDEBAR_RESERVE_WIDTH
  const step = options.step ?? SIDEBAR_KEYBOARD_STEP

  const initial = readStoredWidth(options.storageKey)
  const preferredWidth = ref(initial)
  const viewportWidth = ref(typeof window !== 'undefined' ? window.innerWidth : 0)
  const resizing = ref(false)

  const maxWidth = computed(() => {
    if (viewportWidth.value > 0) {
      return Math.max(minWidth, Math.min(maxCeiling, Math.floor(viewportWidth.value - reserveWidth)))
    }
    return maxCeiling
  })

  const width = computed(() => {
    const fallback = typeof defaultWidth === 'function' ? defaultWidth(viewportWidth.value) : defaultWidth
    return clamp(preferredWidth.value ?? fallback, minWidth, maxWidth.value)
  })

  let startX = 0
  let startWidth = 0
  let activePointerId: number | null = null
  let captureTarget: HTMLElement | null = null

  function syncViewport() {
    if (typeof window !== 'undefined') {
      viewportWidth.value = window.innerWidth
    }
  }

  function isDisabled(): boolean {
    return options.disabled?.() ?? false
  }

  function onPointerMove(event: PointerEvent) {
    if (!resizing.value) return
    if (activePointerId !== null && event.pointerId !== activePointerId) return
    const next = clamp(Math.round(startWidth + (event.clientX - startX)), minWidth, maxWidth.value)
    preferredWidth.value = next
  }

  function finishDrag(persist: boolean) {
    if (!resizing.value) return
    if (captureTarget && activePointerId !== null) {
      try {
        if (captureTarget.hasPointerCapture?.(activePointerId)) {
          captureTarget.releasePointerCapture(activePointerId)
        }
      } catch {
        // Ignore if pointer capture is already released or unsupported.
      }
    }
    if (typeof window !== 'undefined') {
      window.removeEventListener('pointermove', onPointerMove)
      window.removeEventListener('pointerup', onPointerEnd)
      window.removeEventListener('pointercancel', onPointerEnd)
      window.removeEventListener('blur', onWindowBlur)
    }
    resizing.value = false
    activePointerId = null
    captureTarget = null
    setBodyResizing(false)
    if (persist) {
      writeStoredWidth(options.storageKey, width.value)
    }
  }

  function onPointerEnd(event: PointerEvent) {
    if (!resizing.value) return
    if (activePointerId !== null && event.pointerId !== activePointerId) return
    finishDrag(true)
  }

  function onWindowBlur() {
    finishDrag(true)
  }

  function onPointerDown(event: PointerEvent) {
    if (isDisabled()) return
    if (event.button !== 0) return
    if (resizing.value) finishDrag(true)
    event.preventDefault()
    syncViewport()
    startX = event.clientX
    startWidth = width.value
    activePointerId = event.pointerId
    captureTarget = event.currentTarget instanceof HTMLElement ? event.currentTarget : null
    try {
      captureTarget?.setPointerCapture?.(event.pointerId)
    } catch {
      // Ignore synthetic events or environments without pointer capture.
    }
    resizing.value = true
    setBodyResizing(true)
    if (typeof window !== 'undefined') {
      window.addEventListener('pointermove', onPointerMove)
      window.addEventListener('pointerup', onPointerEnd)
      window.addEventListener('pointercancel', onPointerEnd)
      window.addEventListener('blur', onWindowBlur)
    }
  }

  function setWidth(next: number) {
    preferredWidth.value = clamp(Math.round(next), minWidth, maxWidth.value)
    writeStoredWidth(options.storageKey, width.value)
  }

  function reset() {
    if (isDisabled()) return
    if (typeof defaultWidth === 'function') {
      // 重置后恢复按窗口计算的宽度，不把当前窗口宽度固化为偏好。
      preferredWidth.value = null
      try { resolveStorage()?.removeItem(options.storageKey) } catch { /* In-memory reset still applies. */ }
    } else {
      setWidth(defaultWidth)
    }
  }

  function onKeyDown(event: KeyboardEvent) {
    if (isDisabled()) return
    if (event.key === 'ArrowLeft') {
      event.preventDefault()
      setWidth(width.value - step)
    } else if (event.key === 'ArrowRight') {
      event.preventDefault()
      setWidth(width.value + step)
    } else if (event.key === 'Home') {
      event.preventDefault()
      setWidth(minWidth)
    } else if (event.key === 'End') {
      event.preventDefault()
      setWidth(maxWidth.value)
    }
  }

  function stop() {
    finishDrag(true)
  }

  if (typeof window !== 'undefined') {
    window.addEventListener('resize', syncViewport, { passive: true })
  }

  const stopDisabledWatch = options.disabled
    ? watch(
        () => options.disabled?.() ?? false,
        disabledNow => {
          if (disabledNow) finishDrag(false)
        },
      )
    : null

  function dispose() {
    finishDrag(false)
    stopDisabledWatch?.()
    if (typeof window !== 'undefined') {
      window.removeEventListener('resize', syncViewport)
    }
  }

  if (getCurrentScope()) {
    onScopeDispose(dispose)
  }

  return {
    width,
    minWidth,
    maxWidth,
    resizing: readonly(resizing),
    onPointerDown,
    onKeyDown,
    reset,
    stop,
    dispose,
  }
}
