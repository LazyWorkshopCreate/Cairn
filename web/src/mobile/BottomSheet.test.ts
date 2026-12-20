import { createApp, defineComponent, h, nextTick, ref } from 'vue'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { afterEach, describe, expect, it } from 'vitest'
import BottomSheet from './BottomSheet.vue'

function readCss(relPath: string): string {
  return readFileSync(fileURLToPath(new URL(relPath, import.meta.url)), 'utf8')
}

describe('MS0 CSS token inheritance & BottomSheet geometry', () => {
  afterEach(() => {
    document.body.innerHTML = ''
    document.head.innerHTML = ''
    delete document.documentElement.dataset.layout
    document.body.style.overflow = ''
  })

  it('activates inheritable mobile control CSS variables immediately when html[data-layout="compact"] toggles', () => {
    const styleEl = document.createElement('style')
    styleEl.textContent = `${readCss('../style.css')}\n${readCss('./mobile.css')}`
    document.head.appendChild(styleEl)

    document.documentElement.dataset.layout = 'wide'
    let styles = getComputedStyle(document.documentElement)
    expect(styles.getPropertyValue('--ctrl-h').trim()).toBe('')
    expect(styles.getPropertyValue('--ctrl-font').trim()).toBe('')

    document.documentElement.dataset.layout = 'compact'
    styles = getComputedStyle(document.documentElement)
    expect(styles.getPropertyValue('--ctrl-h').trim()).toBe('44px')
    expect(styles.getPropertyValue('--ctrl-btn-icon').trim()).toBe('44px')
    expect(styles.getPropertyValue('--ctrl-font').trim()).toBe('16px')
    expect(styles.getPropertyValue('--ctrl-meta-font').trim()).toBe('12px')

    const mobileCss = readCss('./mobile.css')
    expect(mobileCss).toContain('.mobile-fullscreen-dialog')
    expect(mobileCss).toContain('var(--app-height, 100dvh)')
    expect(mobileCss).toContain('var(--safe-top)')
    expect(mobileCss).toContain('var(--safe-bottom)')
  })

  it('renders auto, half, and full snap states without safe-top padding on non-full headers', async () => {
    const sfc = readCss('./BottomSheet.vue')
    const headRuleMatch = /\.mobile-sheet-head\s*\{[^}]*\}/.exec(sfc)
    expect(headRuleMatch?.[0]).toBeTruthy()
    expect(headRuleMatch?.[0]).not.toContain('--safe-top')
    expect(sfc).toMatch(/\.mobile-sheet\.is-full\s*\{[^}]*--safe-top/)
    expect(sfc).toMatch(/\.mobile-sheet\.is-half\s*\{[^}]*0\.54/)

    const snap = ref<'auto' | 'half' | 'full'>('auto')
    const open = ref(true)
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(
              BottomSheet,
              {
                open: open.value,
                title: '批注讨论',
                snap: snap.value,
                expandable: true,
                'onUpdate:snap': (v: 'auto' | 'half' | 'full') => {
                  snap.value = v
                },
                onClose: () => {
                  open.value = false
                },
              },
              { default: () => h('p', '内容') },
            )
        },
      }),
    )
    app.mount(mount)
    await nextTick()

    const sheet = () => document.body.querySelector<HTMLElement>('.mobile-sheet')
    expect(sheet()?.classList.contains('is-auto')).toBe(true)
    expect(sheet()?.dataset.snap).toBe('auto')
    expect(document.body.querySelector('.mobile-sheet-handle')).not.toBeNull()

    snap.value = 'half'
    await nextTick()
    expect(sheet()?.classList.contains('is-half')).toBe(true)
    expect(sheet()?.dataset.snap).toBe('half')
    expect(document.body.querySelector('.mobile-sheet-handle')).not.toBeNull()

    const expandBtn = document.body.querySelector<HTMLButtonElement>('.mobile-sheet-expand')
    expect(expandBtn).not.toBeNull()
    expandBtn?.click()
    await nextTick()
    expect(snap.value).toBe('full')
    expect(sheet()?.classList.contains('is-full')).toBe(true)
    expect(document.body.querySelector('.mobile-sheet-handle')).toBeNull()

    expandBtn?.click()
    await nextTick()
    expect(snap.value).toBe('half')
    expect(sheet()?.classList.contains('is-half')).toBe(true)

    app.unmount()
  })

  it('closes on Escape and restores focus to the previously focused trigger', async () => {
    const trigger = document.createElement('button')
    trigger.textContent = '打开'
    document.body.appendChild(trigger)
    trigger.focus()

    const open = ref(false)
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(
              BottomSheet,
              {
                open: open.value,
                title: '测试抽屉',
                onClose: () => {
                  open.value = false
                },
              },
              { default: () => h('button', { type: 'button', class: 'inner-btn' }, '动作') },
            )
        },
      }),
    )
    app.mount(mount)
    await nextTick()

    open.value = true
    await nextTick()
    await nextTick()

    expect(document.body.style.overflow).toBe('hidden')
    const sheetEl = document.body.querySelector('.mobile-sheet')
    expect(sheetEl?.contains(document.activeElement)).toBe(true)

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await nextTick()
    await nextTick()

    expect(open.value).toBe(false)
    expect(document.body.style.overflow).toBe('')
    expect(document.activeElement).toBe(trigger)

    app.unmount()
  })
})
