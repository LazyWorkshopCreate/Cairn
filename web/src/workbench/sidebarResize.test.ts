import { effectScope, nextTick, ref } from 'vue'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import {
  SIDEBAR_DEFAULT_WIDTH,
  SIDEBAR_KEYBOARD_STEP,
  SIDEBAR_MAX_WIDTH,
  SIDEBAR_MIN_WIDTH,
  useSidebarResize,
} from './sidebarResize'

function setViewportWidth(width: number) {
  Object.defineProperty(window, 'innerWidth', { value: width, configurable: true, writable: true })
  window.dispatchEvent(new Event('resize'))
}

function makePointerEvent(type: string, init: Partial<PointerEventInit> = {}): PointerEvent {
  if (typeof PointerEvent !== 'undefined') {
    return new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 1, button: 0, ...init })
  }
  const event = new MouseEvent(type, { bubbles: true, cancelable: true, button: init.button ?? 0, clientX: init.clientX ?? 0 })
  Object.defineProperty(event, 'pointerId', { value: init.pointerId ?? 1 })
  return event as unknown as PointerEvent
}

describe('useSidebarResize', () => {
  const originalInnerWidth = window.innerWidth
  const storageKey = 'cairn.sidebarWidth.test'
  const memoryStore = new Map<string, string>()
  const storageStub = {
    getItem: (key: string) => memoryStore.get(key) ?? null,
    setItem: (key: string, value: string) => { memoryStore.set(key, String(value)) },
    removeItem: (key: string) => { memoryStore.delete(key) },
    clear: () => { memoryStore.clear() },
    key: (index: number) => Array.from(memoryStore.keys())[index] ?? null,
    get length() { return memoryStore.size },
  }

  beforeEach(() => {
    memoryStore.clear()
    Object.defineProperty(window, 'localStorage', { value: storageStub, configurable: true })
    document.body.classList.remove('sidebar-resizing')
    setViewportWidth(1440)
  })

  afterEach(() => {
    memoryStore.clear()
    document.body.classList.remove('sidebar-resizing')
    setViewportWidth(originalInnerWidth)
  })

  it('uses default width when storage is empty and restores clamped stored width', () => {
    const s1 = useSidebarResize({ storageKey })
    expect(s1.width.value).toBe(SIDEBAR_DEFAULT_WIDTH)
    s1.dispose()

    window.localStorage.setItem(storageKey, '312')
    const s2 = useSidebarResize({ storageKey })
    expect(s2.width.value).toBe(312)
    s2.dispose()

    window.localStorage.setItem(storageKey, '9999')
    const s3 = useSidebarResize({ storageKey })
    expect(s3.width.value).toBe(SIDEBAR_MAX_WIDTH)
    s3.dispose()

    window.localStorage.setItem(storageKey, '40')
    const s4 = useSidebarResize({ storageKey })
    expect(s4.width.value).toBe(SIDEBAR_MIN_WIDTH)
    s4.dispose()
  })

  it('drags to resize, clamps bounds, toggles body class, and persists on pointerup', () => {
    const resize = useSidebarResize({ storageKey })

    resize.onPointerDown(makePointerEvent('pointerdown', { clientX: 220, pointerId: 7 }))
    expect(resize.resizing.value).toBe(true)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(true)

    // Ignore foreign pointerId
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 400, pointerId: 99 }))
    expect(resize.width.value).toBe(SIDEBAR_DEFAULT_WIDTH)

    // Widen by 90px -> 310px (not persisted yet until drag finishes)
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 310, pointerId: 7 }))
    expect(resize.width.value).toBe(310)
    expect(window.localStorage.getItem(storageKey)).toBeNull()

    // Clamp to max
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 1000, pointerId: 7 }))
    expect(resize.width.value).toBe(SIDEBAR_MAX_WIDTH)

    // Clamp to min
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: -200, pointerId: 7 }))
    expect(resize.width.value).toBe(SIDEBAR_MIN_WIDTH)

    // Move to 285px and release
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 285, pointerId: 7 }))
    window.dispatchEvent(makePointerEvent('pointerup', { clientX: 285, pointerId: 7 }))
    expect(resize.resizing.value).toBe(false)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(false)
    expect(resize.width.value).toBe(285)
    expect(window.localStorage.getItem(storageKey)).toBe('285')

    resize.dispose()
  })

  it('ignores non-primary mouse buttons and cleans up on window blur, disable, or scope dispose', async () => {
    const disabled = ref(false)
    const scope = effectScope()
    const resize = scope.run(() => useSidebarResize({ storageKey, disabled: () => disabled.value }))!

    // Right click ignored
    resize.onPointerDown(makePointerEvent('pointerdown', { button: 2, clientX: 220 }))
    expect(resize.resizing.value).toBe(false)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(false)

    // Start drag, then window blurs
    resize.onPointerDown(makePointerEvent('pointerdown', { clientX: 220 }))
    window.dispatchEvent(makePointerEvent('pointermove', { clientX: 260 }))
    window.dispatchEvent(new Event('blur'))
    expect(resize.resizing.value).toBe(false)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(false)
    expect(window.localStorage.getItem(storageKey)).toBe('260')

    // Start drag, then disabled becomes true
    resize.onPointerDown(makePointerEvent('pointerdown', { clientX: 260 }))
    expect(resize.resizing.value).toBe(true)
    disabled.value = true
    await nextTick()
    expect(resize.resizing.value).toBe(false)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(false)

    // Re-enable, start drag, then dispose scope
    disabled.value = false
    await nextTick()
    resize.onPointerDown(makePointerEvent('pointerdown', { clientX: 260 }))
    expect(document.body.classList.contains('sidebar-resizing')).toBe(true)
    scope.stop()
    expect(resize.resizing.value).toBe(false)
    expect(document.body.classList.contains('sidebar-resizing')).toBe(false)
  })

  it('supports keyboard stepping, Home/End, reset, and viewport-aware clamping', () => {
    const resize = useSidebarResize({ storageKey })

    resize.onKeyDown(new KeyboardEvent('keydown', { key: 'ArrowRight', cancelable: true }))
    expect(resize.width.value).toBe(SIDEBAR_DEFAULT_WIDTH + SIDEBAR_KEYBOARD_STEP)
    expect(window.localStorage.getItem(storageKey)).toBe(String(SIDEBAR_DEFAULT_WIDTH + SIDEBAR_KEYBOARD_STEP))

    resize.onKeyDown(new KeyboardEvent('keydown', { key: 'ArrowLeft', cancelable: true }))
    expect(resize.width.value).toBe(SIDEBAR_DEFAULT_WIDTH)

    resize.onKeyDown(new KeyboardEvent('keydown', { key: 'End', cancelable: true }))
    expect(resize.width.value).toBe(SIDEBAR_MAX_WIDTH)

    // Shrink viewport to 780px -> max clamps to 780 - 380 = 400px, then restores when viewport grows
    setViewportWidth(780)
    expect(resize.maxWidth.value).toBe(400)
    expect(resize.width.value).toBe(400)

    setViewportWidth(1440)
    expect(resize.maxWidth.value).toBe(SIDEBAR_MAX_WIDTH)
    expect(resize.width.value).toBe(SIDEBAR_MAX_WIDTH)

    resize.onKeyDown(new KeyboardEvent('keydown', { key: 'Home', cancelable: true }))
    expect(resize.width.value).toBe(SIDEBAR_MIN_WIDTH)

    resize.reset()
    expect(resize.width.value).toBe(SIDEBAR_DEFAULT_WIDTH)
    expect(window.localStorage.getItem(storageKey)).toBe(String(SIDEBAR_DEFAULT_WIDTH))

    resize.dispose()
  })
})
