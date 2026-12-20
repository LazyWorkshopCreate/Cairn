import type { KatexOptions } from 'katex'

interface MathTarget {
  sourceBlock: HTMLElement
  expression: string
  displayMode: boolean
  blockWrapper: boolean
  blockKey: string | null
}

const MAX_MATH_NODES = 200
const MAX_MATH_LENGTH = 20000
const MATH_RENDERED_ATTR = 'data-math-rendered'
const MATH_FENCED_SELECTOR = 'pre code.language-math, pre code.language-latex, pre code.language-katex'

function unwrapMathExpression(raw: string, fallbackDisplayMode: boolean): { expression: string; displayMode: boolean } {
  const trimmed = raw.trim()
  if (trimmed.startsWith('\\[') && trimmed.endsWith('\\]') && trimmed.length >= 4) {
    return { expression: trimmed.slice(2, -2).trim(), displayMode: true }
  }
  if (trimmed.startsWith('\\(') && trimmed.endsWith('\\)') && trimmed.length >= 4) {
    return { expression: trimmed.slice(2, -2).trim(), displayMode: false }
  }
  if (trimmed.startsWith('$$') && trimmed.endsWith('$$') && trimmed.length >= 4) {
    return { expression: trimmed.slice(2, -2).trim(), displayMode: true }
  }
  return { expression: trimmed, displayMode: fallbackDisplayMode }
}

/**
 * 桌面离线预览 CSP 禁止 style-src 'unsafe-inline'，仅渲染纯 MathML 避免内联样式被拦截；
 * 在线服务端预览允许 style-src 'self' 'unsafe-inline'，使用 htmlAndMathml + KaTeX 字体渲染。
 */
function resolveOutputMode(doc: Document): KatexOptions['output'] {
  const metaCsp = doc.querySelector('meta[http-equiv="Content-Security-Policy"]')?.getAttribute('content')
  if (!metaCsp) return 'htmlAndMathml'
  const styleDirective = /(?:^|;)\s*style-src\s+([^;]+)/i.exec(metaCsp)?.[1] ?? ''
  if (styleDirective && !styleDirective.includes("'unsafe-inline'")) {
    return 'mathml'
  }
  return 'htmlAndMathml'
}

function collectMathTargets(root: ParentNode): MathTarget[] {
  const targets: MathTarget[] = []
  const seenBlocks = new Set<HTMLElement>()

  for (const node of Array.from(root.querySelectorAll<HTMLElement>(`.math:not([${MATH_RENDERED_ATTR}])`))) {
    if (targets.length >= MAX_MATH_NODES) break
    if (seenBlocks.has(node) || node.closest(`[${MATH_RENDERED_ATTR}]`)) continue
    const isDiv = node.localName === 'div'
    const { expression, displayMode } = unwrapMathExpression(node.textContent ?? '', isDiv)
    if (!expression || expression.length > MAX_MATH_LENGTH) continue
    seenBlocks.add(node)
    targets.push({
      sourceBlock: node,
      expression,
      displayMode,
      blockWrapper: isDiv,
      blockKey: node.getAttribute('data-kb-block'),
    })
  }

  for (const code of Array.from(root.querySelectorAll<HTMLElement>(MATH_FENCED_SELECTOR))) {
    if (targets.length >= MAX_MATH_NODES) break
    const pre = code.parentElement
    if (!pre || pre.localName !== 'pre' || seenBlocks.has(pre) || pre.hasAttribute(MATH_RENDERED_ATTR)) continue
    const expression = (code.textContent ?? '').trim()
    if (!expression || expression.length > MAX_MATH_LENGTH) continue
    seenBlocks.add(pre)
    targets.push({
      sourceBlock: pre,
      expression,
      displayMode: true,
      blockWrapper: true,
      blockKey: pre.getAttribute('data-kb-block'),
    })
  }

  return targets
}

function buildMathWrapper(
  doc: Document,
  target: MathTarget,
  renderedMarkup: string,
): HTMLElement | null {
  const holder = document.createElement('template')
  holder.innerHTML = renderedMarkup.trim()
  if (!holder.content.firstElementChild) return null
  const wrapper = doc.createElement(target.blockWrapper ? 'div' : 'span')
  wrapper.className = target.blockWrapper ? 'knowledge-math-block' : 'knowledge-math-inline'
  wrapper.setAttribute(MATH_RENDERED_ATTR, 'true')
  wrapper.setAttribute('data-math-source', target.expression)
  if (target.blockKey && /^b\d+$/.test(target.blockKey)) {
    wrapper.setAttribute('data-kb-block', target.blockKey)
  }
  wrapper.append(doc.importNode(holder.content, true))
  return wrapper
}

function noteMathFailure(doc: Document, sourceBlock: Element, reason: string): void {
  if (!sourceBlock.parentElement) return
  sourceBlock.setAttribute(MATH_RENDERED_ATTR, 'error')
  const note = doc.createElement(sourceBlock.localName === 'div' || sourceBlock.localName === 'pre' ? 'p' : 'span')
  note.className = 'preview-math-failed'
  note.setAttribute('role', 'note')
  const detail = reason.trim().split('\n')[0].slice(0, 160)
  note.textContent = `（公式未能渲染：${detail || '语法错误'}）`
  sourceBlock.after(note)
}

async function renderMathInScope(root: ParentNode, doc: Document): Promise<void> {
  const targets = collectMathTargets(root)
  if (!targets.length) return
  try {
    const katex = (await import('katex')).default
    const output = resolveOutputMode(doc)
    for (const target of targets) {
      if (!target.sourceBlock.parentElement) continue
      try {
        const rendered = katex.renderToString(target.expression, {
          displayMode: target.displayMode,
          throwOnError: false,
          strict: 'ignore',
          trust: false,
          output,
          maxSize: 500,
          maxExpand: 1000,
        })
        const wrapper = buildMathWrapper(doc, target, rendered)
        if (!wrapper) {
          noteMathFailure(doc, target.sourceBlock, '公式输出为空')
          continue
        }
        target.sourceBlock.replaceWith(wrapper)
      } catch (cause) {
        noteMathFailure(doc, target.sourceBlock, cause instanceof Error ? cause.message : String(cause))
      }
    }
  } catch {
    /* KaTeX 模块加载失败时保留原始公式文本 */
  }
}

/**
 * 在局部容器元素内渲染 `.math` 与 `language-math`/`latex`/`katex` 公式块（如任务详情与编辑器实时预览）。
 */
export async function renderMathInElement(root: HTMLElement | null | undefined): Promise<void> {
  if (!root || !root.ownerDocument) return
  await renderMathInScope(root, root.ownerDocument)
}

/**
 * 在同源、禁脚本的文档预览或离线 srcdoc 中渲染 Markdig `.math` 与 `language-math`/`latex` 公式块。
 * KaTeX 严格禁用 trust 与脚本执行，仅产出安全的 HTML / MathML 节点。
 */
export async function renderMathInDocument(doc: Document | null | undefined): Promise<void> {
  if (!doc) return
  await renderMathInScope(doc, doc)
}
