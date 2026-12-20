import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { createApp, h, nextTick, ref } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import { enhancePreviewDocument, type PreviewContentPayload } from './documentEnhancer'
import PreviewContentViewer from './PreviewContentViewer.vue'

describe('preview fullscreen icon controls', () => {
  it('renders icon-only fullscreen trigger buttons for diagrams, images, and tables with accessible labels', async () => {
    const doc = document.implementation.createHTMLDocument('preview')
    doc.body.innerHTML =
      '<article class="knowledge-preview">' +
      '<svg id="knowledge-diagram-1" viewBox="0 0 120 60"><rect width="120" height="60"/></svg>' +
      '<img src="/v1/workspaces/w1/files/a.png" alt="示例图" />' +
      '<table><thead><tr><th>列</th></tr></thead><tbody><tr><td>值</td></tr></tbody></table>' +
      '</article>'
    const frame = { contentDocument: doc } as unknown as HTMLIFrameElement
    const opened: PreviewContentPayload[] = []

    enhancePreviewDocument(frame, { onOpenContent: payload => opened.push(payload) })
    await Promise.resolve()

    const buttons = Array.from(doc.querySelectorAll<HTMLButtonElement>('button.preview-zoom-button'))
    expect(buttons).toHaveLength(3)

    const labels = buttons.map(button => ({
      text: button.textContent?.trim(),
      ariaLabel: button.getAttribute('aria-label'),
      title: button.title,
      hasSvg: button.querySelector('svg path') !== null
    }))
    expect(labels).toEqual([
      { text: '', ariaLabel: '全屏查看图表', title: '全屏查看图表', hasSvg: true },
      { text: '', ariaLabel: '全屏查看图片', title: '全屏查看图片', hasSvg: true },
      { text: '', ariaLabel: '全屏查看表格', title: '全屏查看表格', hasSvg: true }
    ])

    buttons[0].click()
    buttons[2].click()
    expect(opened.map(item => item.kind)).toEqual(['diagram', 'table'])
  })

  it('renders crisp SVG icon buttons in PreviewContentViewer for diagram and table modes', async () => {
    const host = document.createElement('div')
    document.body.append(host)
    const open = ref(true)
    const payload = ref<PreviewContentPayload>({
      kind: 'diagram',
      html: '<svg id="knowledge-diagram-1" viewBox="0 0 100 50"><rect width="100" height="50"/></svg>',
      source: 'flowchart LR\nA-->B',
      alt: '图表'
    })
    const onClose = vi.fn(() => {
      open.value = false
    })

    const app = createApp({
      render: () => h(PreviewContentViewer, { open: open.value, payload: payload.value, onClose })
    })
    app.mount(host)
    await nextTick()

    const dialog = document.body.querySelector('.preview-content-viewer')!
    expect(dialog).not.toBeNull()

    const topButtons = Array.from(dialog.querySelectorAll<HTMLElement>('.pcv-top .pcv-button'))
    expect(topButtons.map(item => item.getAttribute('aria-label'))).toEqual(['关闭', '查看源码'])
    for (const btn of topButtons) {
      expect(btn.textContent?.trim()).toBe('')
      expect(btn.querySelector('svg')).not.toBeNull()
    }

    const bottomButtons = Array.from(dialog.querySelectorAll<HTMLElement>('.pcv-bottom .pcv-button'))
    expect(bottomButtons.map(item => item.getAttribute('aria-label'))).toEqual([
      '缩小', '放大', '重置', '适应屏幕', '向上平移', '向下平移', '向左平移', '向右平移'
    ])
    for (const btn of bottomButtons) {
      expect(btn.textContent?.trim()).toBe('')
      expect(btn.querySelector('svg')).not.toBeNull()
    }

    const sourceToggle = dialog.querySelector<HTMLButtonElement>('[aria-label="查看源码"]')!
    sourceToggle.click()
    await nextTick()
    const copyBtn = dialog.querySelector<HTMLButtonElement>('[aria-label="复制源码"]')
    expect(copyBtn).not.toBeNull()
    expect(copyBtn?.textContent?.trim()).toBe('')
    expect(copyBtn?.querySelector('svg')).not.toBeNull()

    payload.value = {
      kind: 'table',
      html: '<table><thead><tr><th>A</th></tr></thead><tbody><tr><td>1</td></tr></tbody></table>',
      source: '',
      alt: '表格'
    }
    await nextTick()

    const tableButtons = Array.from(dialog.querySelectorAll<HTMLElement>('.pcv-bottom .pcv-button'))
    expect(tableButtons.map(item => item.getAttribute('aria-label'))).toEqual([
      '缩小表格字号', '放大表格字号', '重置'
    ])
    for (const btn of tableButtons) {
      expect(btn.textContent?.trim()).toBe('')
      expect(btn.querySelector('svg')).not.toBeNull()
    }

    dialog.querySelector<HTMLButtonElement>('[aria-label="关闭"]')!.click()
    await nextTick()
    expect(onClose).toHaveBeenCalledTimes(1)

    app.unmount()
    host.remove()
  })

  it('renders fullscreen diagrams in a zero-egress sandboxed iframe and keeps host DOM free of style elements', async () => {
    const pcvSource = readFileSync(resolve(__dirname, './PreviewContentViewer.vue'), 'utf8')
    expect(pcvSource).toMatch(/\.pcv-diagram-frame\s*\{[^}]*width:\s*100%/)
    expect(pcvSource).toMatch(/\.pcv-stage\s*\{[^}]*color:\s*#1f2328/)
    expect(pcvSource).toMatch(/sandbox=""/)

    const host = document.createElement('div')
    document.body.append(host)
    const payload = ref<PreviewContentPayload>({
      kind: 'diagram',
      html:
        '<svg id="knowledge-diagram-flow" width="100%" viewBox="0 0 600 300" style="max-width: 600px;">' +
        '<style>#knowledge-diagram-flow .node rect{fill:#ececff;stroke:#9370db}</style>' +
        '<g class="node"><rect width="180" height="54" />' +
        '<foreignObject width="160" height="40"><div xmlns="http://www.w3.org/1999/xhtml"><span class="nodeLabel"><p>项目工作流引擎</p></span></div></foreignObject>' +
        '</g></svg>',
      source: 'flowchart LR\nA["项目工作流引擎"] --> B["PostgreSQL 18"]',
      alt: ''
    })

    const app = createApp({
      render: () => h(PreviewContentViewer, { open: true, payload: payload.value })
    })
    app.mount(host)
    await nextTick()
    await nextTick()

    const dialog = document.body.querySelector('.preview-content-viewer')!
    const stage = dialog.querySelector<HTMLElement>('.pcv-stage')!
    const canvas = dialog.querySelector<HTMLElement>('.pcv-canvas')!
    const frame = dialog.querySelector<HTMLIFrameElement>('.pcv-diagram-frame')!

    // 宿主文档不再插入任何 <style>，图表样式只存在于 srcdoc 沙箱里。
    expect(document.body.querySelectorAll('style')).toHaveLength(0)
    expect(frame.getAttribute('sandbox')).toBe('')
    expect(frame.getAttribute('referrerpolicy')).toBe('no-referrer')
    const srcdoc = frame.getAttribute('srcdoc') ?? ''
    expect(srcdoc).toContain("default-src 'none'")
    expect(srcdoc).toContain('.node rect{fill:#ececff;stroke:#9370db}')
    expect(srcdoc).toContain('项目工作流引擎')
    expect(srcdoc).not.toContain('<script')

    // Simulate desktop stage 1232x732 (available 1200x700) and click "适应屏幕"
    Object.defineProperty(stage, 'clientWidth', { configurable: true, value: 1232 })
    Object.defineProperty(stage, 'clientHeight', { configurable: true, value: 732 })
    dialog.querySelector<HTMLButtonElement>('[aria-label="适应屏幕"]')!.click()
    await nextTick()

    // Vector diagram 600x300 scales smoothly up to 2x (1200px) to fill the stage crisply
    expect(canvas.style.width).toBe('1200px')
    expect(frame.style.height).toBe('600px')
    expect(dialog.querySelector('.pcv-scale')?.textContent).toBe('200%')

    app.unmount()
    host.remove()
  })
})
