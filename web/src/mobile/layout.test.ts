import { createApp, defineComponent, h, nextTick } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'

function setViewport(width: number, height: number, vvHeight = height) {
  Object.defineProperty(window, 'innerWidth', { configurable: true, value: width })
  Object.defineProperty(window, 'innerHeight', { configurable: true, value: height })
  Object.defineProperty(window, 'visualViewport', {
    configurable: true,
    value: {
      width,
      height: vvHeight,
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    },
  })
}

describe('responsive mobile layout & keyboardOpen guard', () => {
  afterEach(() => {
    vi.resetModules()
    vi.restoreAllMocks()
    document.body.innerHTML = ''
    document.documentElement.classList.remove('keyboard-open')
  })

  it('keeps keyboardOpen false and MobileTabBar visible on viewport shrink without editable focus', async () => {
    vi.resetModules()
    vi.stubGlobal(
      'matchMedia',
      vi.fn().mockReturnValue({
        matches: true,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }),
    )
    setViewport(390, 844, 844)

    const { layoutState, startLayoutTracking, stopLayoutTracking } = await import('./layout')
    const { default: MobileTabBar } = await import('./MobileTabBar.vue')

    startLayoutTracking()
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        render: () => h(MobileTabBar, { active: 'knowledge', hidden: layoutState.keyboardOpen }),
      }),
    )
    app.mount(mount)
    await nextTick()

    setViewport(390, 560, 560)
    window.dispatchEvent(new Event('resize'))
    await new Promise((resolve) => setTimeout(resolve, 100))
    await nextTick()

    expect(layoutState.keyboardOpen).toBe(false)
    const nav = mount.querySelector('nav')
    expect(nav).not.toBeNull()
    expect(nav?.classList.contains('is-hidden')).toBe(false)

    app.unmount()
    stopLayoutTracking()
  })

  it('opens keyboard state when editable element is focused on coarse pointer and clears on focusout', async () => {
    vi.resetModules()
    vi.stubGlobal(
      'matchMedia',
      vi.fn().mockReturnValue({
        matches: true,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }),
    )
    setViewport(390, 844, 844)

    const { layoutState, startLayoutTracking, stopLayoutTracking } = await import('./layout')
    startLayoutTracking()

    const input = document.createElement('input')
    document.body.appendChild(input)
    input.focus()

    setViewport(390, 844, 520)
    window.dispatchEvent(new Event('resize'))
    await new Promise((resolve) => setTimeout(resolve, 100))

    expect(layoutState.keyboardOpen).toBe(true)

    input.blur()
    input.dispatchEvent(new FocusEvent('focusout', { bubbles: true }))
    await new Promise((resolve) => window.requestAnimationFrame(() => resolve(undefined)))
    await nextTick()

    expect(layoutState.keyboardOpen).toBe(false)

    stopLayoutTracking()
  })

  it('uses stableLayoutHeight when resolving layout level while a mobile editable input is focused', async () => {
    vi.resetModules()
    vi.stubGlobal(
      'matchMedia',
      vi.fn().mockReturnValue({
        matches: true,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }),
    )
    setViewport(900, 844, 844)
    const { layoutState, startLayoutTracking, stopLayoutTracking } = await import('./layout')
    startLayoutTracking()
    expect(layoutState.level).toBe('medium')

    const input = document.createElement('input')
    document.body.appendChild(input)
    input.focus()

    setViewport(900, 420, 420)
    window.dispatchEvent(new Event('resize'))
    await new Promise((resolve) => setTimeout(resolve, 100))
    expect(layoutState.level).toBe('medium')

    stopLayoutTracking()
  })

})
