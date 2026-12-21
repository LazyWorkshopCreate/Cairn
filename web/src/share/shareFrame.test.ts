import { describe, expect, it, vi } from 'vitest'
import { mountShareFrame } from './shareFrame'

vi.mock('../preview/mermaidRenderer', () => ({
  renderMermaidInDocument: vi.fn(async (doc: Document | null | undefined) => {
    if (!doc) return
    const code = doc.querySelector('pre code.language-mermaid')
    const pre = code?.parentElement
    if (!code || !pre) return
    const svg = doc.createElementNS('http://www.w3.org/2000/svg', 'svg')
    svg.setAttribute('id', 'knowledge-diagram-test-0')
    svg.setAttribute('viewBox', '0 0 120 60')
    svg.setAttribute('data-mermaid-source', code.textContent ?? '')
    const style = doc.createElementNS('http://www.w3.org/2000/svg', 'style')
    style.textContent = '.node{fill:#fff}'
    svg.append(style)
    pre.replaceWith(svg)
  })
}))

async function attachFrame(kind: 'markdown' | 'html', innerHtml: string) {
  const frame = document.createElement('iframe')
  frame.id = 'knowledge-share-frame'
  frame.dataset.nodeKind = kind
  frame.srcdoc = `<!doctype html><html><head></head><body><article class="knowledge-preview markdown-body">${innerHtml}</article></body></html>`
  document.body.append(frame)
  const doc = frame.contentDocument!
  // happy-dom may fire the iframe load event while the srcdoc is still interactive.
  await vi.waitFor(() => expect(doc.readyState).toBe('complete'))
  return { frame, doc }
}

describe('mountShareFrame', () => {
  it('renders Mermaid diagrams, KaTeX math and zoom triggers for markdown shares', async () => {
    document.body.innerHTML = ''
    const { frame, doc } = await attachFrame(
      'markdown',
      '<p>公式：<span class="math">\\(x^2 + y^2\\)</span></p>' +
        '<div class="math">\\[S_{mem}(a \\mid x)\\]</div>' +
        '<pre><code class="language-mermaid">flowchart TD\nA-->B</code></pre>' +
        '<img src="/share/slug12345678/assets/00000000-0000-0000-0000-000000000001?token=t" alt="示例图" />'
    )
    const opened: string[] = []
    const cleanup = mountShareFrame(frame, {
      onOpenContent: payload => opened.push(`${payload.kind}:${payload.source}`)
    })

    await vi.waitFor(() => {
      expect(doc.getElementById('knowledge-share-frame-style')).not.toBeNull()
      expect(doc.querySelectorAll('.katex')).toHaveLength(2)
      expect(doc.querySelectorAll('.katex-display')).toHaveLength(1)
      expect(doc.querySelector('#knowledge-diagram-test-0')).not.toBeNull()
      expect(doc.querySelectorAll('.preview-zoomable-diagram')).toHaveLength(1)
      expect(doc.querySelectorAll('.preview-zoomable-image')).toHaveLength(1)
    })
    expect(frame.style.height).toMatch(/^\d+px$/)

    const diagramButton = doc.querySelector('.preview-zoomable-diagram .preview-zoom-button') as HTMLButtonElement
    diagramButton.click()
    const imageButton = doc.querySelector('.preview-zoomable-image .preview-zoom-button') as HTMLButtonElement
    imageButton.click()

    expect(opened[0]).toContain('diagram:flowchart TD')
    expect(opened[1]).toContain('image:')

    cleanup()
    frame.remove()
  })

  it('enhances HTML shares without rewriting Mermaid or KaTeX blocks', async () => {
    document.body.innerHTML = ''
    const { frame, doc } = await attachFrame(
      'html',
      '<p><span class="math">\\(x\\)</span></p>' +
        '<table><thead><tr><th>列</th></tr></thead><tbody><tr><td>值</td></tr></tbody></table>'
    )
    const opened: string[] = []
    const cleanup = mountShareFrame(frame, {
      onOpenContent: payload => opened.push(payload.kind)
    })

    await vi.waitFor(() => {
      expect(doc.querySelectorAll('.preview-zoomable-table')).toHaveLength(1)
    })
    expect(doc.querySelectorAll('.katex')).toHaveLength(0)
    const tableButton = doc.querySelector('.preview-zoomable-table .preview-zoom-button') as HTMLButtonElement
    tableButton.click()
    expect(opened).toEqual(['table'])

    cleanup()
    frame.remove()
  })
})
