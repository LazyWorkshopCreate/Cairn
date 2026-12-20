import { describe, expect, it } from 'vitest'
import { enhancePreviewDocument } from './documentEnhancer'
import { renderMathInDocument } from './mathRenderer'

describe('mathRenderer', () => {
  it('renders Markdig inline math, display math, fenced math/latex blocks, and preserves idempotency', async () => {
    const doc = document.implementation.createHTMLDocument('math-preview')
    doc.body.innerHTML = [
      '<p data-kb-block="b0">给定 <span class="math">\\(S_{\\text{mem}}(a \\mid x)\\)</span> 与 <span class="math">\\(\\Delta V &lt; 0\\)</span>。</p>',
      '<div class="math">\\[\nS_{\\text{mem}}(a \\mid x) = \\sum_{k \\in M^+(x,a)} \\omega_k \\times \\mathrm{LCB}_{90}(\\Delta V_k) - \\lambda_{\\text{fric}} \\times \\hat{p}_{\\text{reject}}(x,a)\n\\]</div>',
      '<pre data-kb-block="b1"><code class="language-math">E[\\Delta \\mathrm{RevPAC}] = \\sqrt{a^2 + b^2}</code></pre>',
      '<pre data-kb-block="b2"><code class="language-text">E = mc^2</code></pre>'
    ].join('\n')

    await renderMathInDocument(doc)
    await renderMathInDocument(doc)

    expect(doc.querySelectorAll('.math')).toHaveLength(0)
    const inlineRendered = doc.querySelectorAll('.knowledge-math-inline .katex')
    expect(inlineRendered).toHaveLength(2)
    expect(doc.querySelector('.knowledge-math-inline')?.getAttribute('data-math-source')).toBe('S_{\\text{mem}}(a \\mid x)')

    const blockRendered = doc.querySelectorAll('.knowledge-math-block .katex-display')
    expect(blockRendered).toHaveLength(2)
    expect(doc.querySelector('.knowledge-math-block[data-kb-block="b1"]')?.getAttribute('data-math-source'))
      .toContain('\\sqrt{a^2 + b^2}')

    // Plain code blocks remain literal source text.
    expect(doc.querySelector('pre[data-kb-block="b2"] code.language-text')?.textContent).toBe('E = mc^2')
    expect(doc.querySelector('script')).toBeNull()
  })

  it('uses pure MathML output without inline styles under desktop strict style-src self CSP', async () => {
    const doc = document.implementation.createHTMLDocument('desktop-math')
    const meta = doc.createElement('meta')
    meta.setAttribute('http-equiv', 'Content-Security-Policy')
    meta.setAttribute('content', "default-src 'none'; script-src 'none'; style-src 'self'; font-src 'self';")
    doc.head.append(meta)

    const div = doc.createElement('div')
    div.className = 'math'
    div.textContent = '\\[\\frac{a}{b} = \\sum_{i=1}^{n} x_i\\]'
    doc.body.append(div)

    await renderMathInDocument(doc)

    const mathEl = doc.querySelector('.knowledge-math-block math')
    expect(mathEl).not.toBeNull()
    expect(doc.querySelector('.knowledge-math-block [style]')).toBeNull()
    expect(doc.querySelector('.knowledge-math-block .katex-html')).toBeNull()
  })

  it('keeps trust disabled and prevents documentEnhancer from mistaking KaTeX svg glyphs for Mermaid diagrams', async () => {
    const doc = document.implementation.createHTMLDocument('katex-svg-safety')
    doc.body.innerHTML = [
      '<p>根式与危险命令：</p>',
      '<div class="math">\\[\\sqrt{\\frac{a}{b}} + \\href{javascript:alert(1)}{x}\\]</div>'
    ].join('')

    await renderMathInDocument(doc)

    const frame = document.createElement('iframe')
    Object.defineProperty(frame, 'contentDocument', { value: doc })
    enhancePreviewDocument(frame, { onOpenContent: () => {} })
    await Promise.resolve()

    expect(doc.querySelector('a[href*="javascript:"]')).toBeNull()
    expect(doc.querySelector('.preview-zoomable-diagram')).toBeNull()
    expect(doc.getElementById('preview-enhance-style')?.textContent).toContain('.knowledge-preview .katex svg')
  })
})
