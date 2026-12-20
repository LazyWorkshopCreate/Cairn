import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it, vi } from 'vitest'

vi.mock('mermaid', () => ({
  default: {
    initialize: vi.fn(),
    parse: vi.fn(async () => true),
    render: vi.fn(async (id: string) => ({
      svg: `<svg id="${id}" viewBox="0 0 120 60"><rect width="120" height="60"/></svg>`
    }))
  }
}))

import { renderMermaidInDocument } from './mermaidRenderer'

function extractReducedMotionCssBodies(css: string): string {
  const bodies: string[] = []
  const pattern = /@media\s*\(\s*prefers-reduced-motion\s*:\s*reduce\s*\)\s*\{/g
  for (const match of css.matchAll(pattern)) {
    const start = (match.index ?? 0) + match[0].length
    let depth = 1
    let end = start
    while (end < css.length && depth > 0) {
      if (css[end] === '{') depth++
      else if (css[end] === '}') depth--
      end++
    }
    bodies.push(css.slice(start, end - 1))
  }
  return bodies.join('\n')
}

describe('mermaidRenderer & reduced-motion CSS safety', () => {
  it('resets transitions and animations on svg subtrees inside prefers-reduced-motion: reduce in style.css', () => {
    const css = readFileSync(resolve(__dirname, '../style.css'), 'utf8')
    const reducedCss = extractReducedMotionCssBodies(css)
    expect(reducedCss).toContain('svg')

    const styleEl = document.createElement('style')
    styleEl.textContent = reducedCss
    document.head.append(styleEl)

    const host = document.createElement('div')
    const button = document.createElement('button')
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg')
    const foreignObject = document.createElementNS('http://www.w3.org/2000/svg', 'foreignObject')
    const htmlDiv = document.createElement('div')
    const htmlSpan = document.createElement('span')
    htmlSpan.textContent = '示例节点'
    htmlDiv.append(htmlSpan)
    foreignObject.append(htmlDiv)
    svg.append(foreignObject)
    host.append(button, svg)
    document.body.append(host)

    try {
      expect(getComputedStyle(button).transitionDuration).toBe('.01ms')
      for (const el of [svg, foreignObject, htmlDiv, htmlSpan]) {
        const computed = getComputedStyle(el)
        expect(computed.transitionDuration).toBe('0s')
        expect(computed.animationDuration).toBe('0s')
      }
    } finally {
      host.remove()
      styleEl.remove()
    }
  })

  it('replaces pre.mermaid blocks with sanitized svg and preserves source attribute', async () => {
    const doc = document.implementation.createHTMLDocument('preview')
    const pre = doc.createElement('pre')
    pre.className = 'mermaid'
    pre.textContent = 'flowchart LR\n  A["起点"] --> B["终点"]'
    doc.body.append(pre)

    await renderMermaidInDocument(doc)

    expect(doc.querySelector('pre.mermaid')).toBeNull()
    const svg = doc.querySelector('svg')
    expect(svg).not.toBeNull()
    expect(svg?.getAttribute('viewBox')).toBe('0 0 120 60')
    expect(svg?.getAttribute('data-mermaid-source')).toBe('flowchart LR\n  A["起点"] --> B["终点"]')
  })
})
