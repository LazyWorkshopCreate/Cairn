import { createApp, defineComponent, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import AgentInstructionsSection from './AgentInstructionsSection.vue'
import { useFullscreen } from './fullscreen'
import { layoutState } from './mobile/layout'
import TaskRichEditor from './tasks/TaskRichEditor.vue'
import TaskRichPreview from './tasks/TaskRichPreview.vue'

const mathState = vi.hoisted(() => ({
  renderMathInElement: vi.fn(async () => {}),
}))

const agentApiMock = vi.hoisted(() => ({
  getAgentInstructions: vi.fn(),
  putAgentInstructions: vi.fn(),
  getAgentRuleTemplates: vi.fn(),
  getAgentRuleTemplate: vi.fn(),
}))

vi.mock('./preview/mathRenderer', () => ({
  renderMathInElement: mathState.renderMathInElement,
}))

vi.mock('./agentInstructionsApi', async original => ({
  ...await original<typeof import('./agentInstructionsApi')>(),
  getAgentInstructions: agentApiMock.getAgentInstructions,
  putAgentInstructions: agentApiMock.putAgentInstructions,
  getAgentRuleTemplates: agentApiMock.getAgentRuleTemplates,
  getAgentRuleTemplate: agentApiMock.getAgentRuleTemplate,
}))

const apps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp(defineComponent({ setup: () => render }))
  app.mount(root)
  apps.push(app)
  return root
}

async function flush(ticks = 6) {
  for (let i = 0; i < ticks; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

describe('S01: inline rule template picker, Esc guards, and rich text scrolling', () => {
  beforeEach(() => {
    layoutState.level = 'wide'
    agentApiMock.getAgentInstructions.mockReset()
    agentApiMock.putAgentInstructions.mockReset()
    agentApiMock.getAgentRuleTemplates.mockReset()
    agentApiMock.getAgentRuleTemplate.mockReset()
    mathState.renderMathInElement.mockReset()
    mathState.renderMathInElement.mockResolvedValue(undefined)
  })

  afterEach(() => {
    for (const app of apps.splice(0)) app.unmount()
    document.body.replaceChildren()
    vi.restoreAllMocks()
  })

  it('opens template picker inline without secondary ElDialog, restores focus on Esc, and ignores Esc when ElMessageBox is visible', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(function (this: HTMLElement) {
      Object.defineProperty(document, 'activeElement', { value: this, configurable: true })
    })
    agentApiMock.getAgentInstructions.mockResolvedValue({
      resourceName: '测试站点',
      content: '初始规则草稿',
      hasContent: true,
      canEdit: true,
      version: 1,
      etag: '"ai-site-1"',
      inherited: [],
      truncatedAncestors: [],
    })
    agentApiMock.getAgentRuleTemplates.mockResolvedValue({
      items: [{ id: 'tpl-1', name: '标准发布规范', category: '发布' }],
      total: 1,
      pageSize: 30,
    })
    agentApiMock.getAgentRuleTemplate.mockResolvedValue({
      id: 'tpl-1',
      name: '标准发布规范',
      isEnabled: true,
      content: '# 规范\n\n- 遵循版本台账',
    })

    const outerEsc = vi.fn()
    document.addEventListener('keydown', outerEsc)

    try {
      const root = mount(() => h(AgentInstructionsSection, { kind: 'site', resourceId: 'site-1', fillHeight: true }))
      await flush()

      expect(root.querySelector('.agent-instructions-section')?.classList.contains('is-fill')).toBe(true)
      const editorRoot = root.querySelector('.task-rich-editor-root')
      expect(editorRoot?.classList.contains('is-fill')).toBe(true)
      const previewModeBtn = Array.from(root.querySelectorAll('.mode-switch button')).find(
        b => b.textContent?.trim() === '预览',
      )
      expect(previewModeBtn?.getAttribute('aria-pressed')).toBe('true')
      expect(root.querySelector('.rich-body.mode-preview')).not.toBeNull()

      const trigger = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === '从模板套用')!
      trigger.click()
      await flush()

      expect(root.querySelector('.agent-template-picker-inline')).not.toBeNull()
      expect(document.body.querySelectorAll('.el-dialog')).toHaveLength(0)

      // When a visible ElMessageBox is open, Esc must pass through to it without closing the inline picker
      const msgOverlay = document.createElement('div')
      msgOverlay.className = 'el-overlay is-message-box'
      document.body.appendChild(msgOverlay)
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
      await flush()
      expect(root.querySelector('.agent-template-picker-inline')).not.toBeNull()
      expect(outerEsc).toHaveBeenCalledTimes(1)
      msgOverlay.remove()
      outerEsc.mockClear()

      // Closing inline picker via Esc prevents outer dialog listeners and restores focus to trigger
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
      await flush()
      expect(outerEsc).not.toHaveBeenCalled()
      expect(root.querySelector('.agent-template-picker-inline')).toBeNull()
      expect(document.activeElement).toBe(trigger)
    } finally {
      document.removeEventListener('keydown', outerEsc)
    }
  })

  it('guards useFullscreen Esc handler when a visible ElMessageBox exists', async () => {
    const outerEsc = vi.fn()
    document.addEventListener('keydown', outerEsc)
    let state!: ReturnType<typeof useFullscreen>
    mount(() => {
      state = useFullscreen()
      return h('div')
    })
    try {
      state.isFullscreen.value = true
      await flush()

      const msgBox = document.createElement('div')
      msgBox.className = 'app-confirm-dialog'
      document.body.appendChild(msgBox)
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
      await flush()
      expect(state.isFullscreen.value).toBe(true)
      expect(outerEsc).toHaveBeenCalledTimes(1)
      msgBox.remove()
      outerEsc.mockClear()

      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
      await flush()
      expect(state.isFullscreen.value).toBe(false)
      expect(outerEsc).not.toHaveBeenCalled()
    } finally {
      document.removeEventListener('keydown', outerEsc)
    }
  })

  it('synchronously wraps TaskRichPreview tables in .rich-table-scroll before KaTeX settles and preserves pre code', async () => {
    let resolveMath!: () => void
    mathState.renderMathInElement.mockImplementation(
      () => new Promise<void>(resolve => { resolveMath = resolve }),
    )

    const markdown = [
      '| C1 | C2 | C3 | C4 | C5 |',
      '|---|---|---|---|---|',
      '| a | b | c | d | e |',
      '',
      '```bash',
      'curl -s https://example.com/very-long-command-line-without-wrapping',
      '```',
    ].join('\n')

    const root = mount(() => h(TaskRichPreview, { content: markdown, format: 'markdown' }))
    await nextTick()
    await nextTick()

    // Wrapped synchronously BEFORE async KaTeX resolves
    const scrollWrap = root.querySelector('.rich-table-scroll')
    expect(scrollWrap).not.toBeNull()
    expect(scrollWrap?.getAttribute('role')).toBe('region')
    expect(scrollWrap?.querySelector('table')).not.toBeNull()
    expect(root.querySelector('pre code')?.textContent).toContain('very-long-command-line-without-wrapping')
    resolveMath?.()
    await flush()
  })

  it('shows desktop wrap toggle in TaskRichEditor, toggles horizontal scroll, and hides toggle in compact mode', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const content = ref('col1 | col2')
    const root = mount(() => h(TaskRichEditor, {
      modelValue: content.value,
      format: 'markdown',
      contextLabel: 'Agent 规则',
      fillHeight: true,
      'onUpdate:modelValue': (v: string) => { content.value = v },
    }))
    await flush()

    const wrapBtn = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === '自动换行')
    expect(wrapBtn).toBeTruthy()
    expect(wrapBtn?.getAttribute('aria-pressed')).toBe('true')
    wrapBtn?.click()
    await flush()
    expect(wrapBtn?.textContent?.trim()).toBe('横向滚动')
    expect(wrapBtn?.getAttribute('aria-pressed')).toBe('false')

    layoutState.level = 'compact'
    await flush()
    expect(Array.from(root.querySelectorAll('button')).some(b => ['自动换行', '横向滚动'].includes(b.textContent?.trim() ?? ''))).toBe(false)
  })

  it('synchronizes scroll bidirectionally between editor and preview panes in TaskRichEditor split mode', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const content = ref('# Title\n\nParagraph 1\n\nParagraph 2')
    const root = mount(() => h(TaskRichEditor, {
      modelValue: content.value,
      format: 'markdown',
      contextLabel: 'Agent 规则',
      defaultMode: 'split',
      fillHeight: true,
      'onUpdate:modelValue': (v: string) => { content.value = v },
    }))
    await vi.waitFor(() => expect(root.querySelector('.cm-scroller')).not.toBeNull())

    const cmScroller = root.querySelector<HTMLElement>('.cm-scroller')!
    const previewPane = root.querySelector<HTMLElement>('.rich-preview-pane')!
    for (const pane of [cmScroller, previewPane]) {
      Object.defineProperty(pane, 'scrollHeight', { configurable: true, value: 1000 })
      Object.defineProperty(pane, 'clientHeight', { configurable: true, value: 200 })
    }

    // Source scroll drives preview pane
    cmScroller.scrollTop = 400
    cmScroller.dispatchEvent(new Event('scroll'))
    expect(previewPane.scrollTop).toBe(400)

    // Programmatic echo from preview while locked must not overwrite source
    previewPane.scrollTop = 380
    previewPane.dispatchEvent(new Event('scroll'))
    expect(cmScroller.scrollTop).toBe(400)

    // After release timeout, preview scroll drives source editor
    await new Promise(resolve => setTimeout(resolve, 140))
    previewPane.scrollTop = 600
    previewPane.dispatchEvent(new Event('scroll'))
    expect(cmScroller.scrollTop).toBe(600)
  })
})
