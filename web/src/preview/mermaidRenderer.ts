import { randomUuid } from '../shared/uuid'
import { sanitizeViewerHtml } from './sanitizeViewerHtml'

const MERMAID_FONT_FAMILY = 'Inter, "Noto Sans SC", "Microsoft YaHei", system-ui, sans-serif'

export async function renderMermaidInDocument(doc: Document | HTMLElement | null | undefined): Promise<void> {
  if (!doc) return
  const embedded = doc.nodeType !== 9
  const owner = embedded ? (doc as HTMLElement).ownerDocument : doc as Document
  const diagrams = Array.from(doc.querySelectorAll<HTMLElement>('pre.mermaid, pre code.language-mermaid'))
  if (!diagrams.length) return
  const hostBody = typeof document !== 'undefined' ? document.body : null
  let scratch: HTMLDivElement | null = null
  try {
    const mermaid = (await import('mermaid')).default
    mermaid.initialize({
      startOnLoad: false,
      securityLevel: 'strict',
      suppressErrorRendering: true,
      maxTextSize: 50000,
      theme: 'neutral',
      layout: 'dagre',
      fontFamily: MERMAID_FONT_FAMILY,
      flowchart: {
        useMaxWidth: true,
        htmlLabels: true,
        padding: 14,
      },
      themeVariables: {
        fontFamily: MERMAID_FONT_FAMILY,
        fontSize: '14px',
      },
    })
    if (hostBody) {
      scratch = document.createElement('div')
      scratch.setAttribute('aria-hidden', 'true')
      scratch.style.cssText =
        `position:fixed;left:-10000px;top:0;visibility:hidden;pointer-events:none;` +
        `font-family:${MERMAID_FONT_FAMILY};font-size:14px;line-height:1.5;` +
        `overflow-wrap:normal;word-break:normal;`
      hostBody.append(scratch)
    }
    for (const [index, code] of diagrams.slice(0, 20).entries()) {
      const definition = code.textContent ?? ''
      if (!definition || definition.length > 5000) continue
      const sourceBlock = code.matches('pre') ? code : code.parentElement
      try {
        if (!(await mermaid.parse(definition, { suppressErrors: true }))) {
          noteDiagramFailure(owner, sourceBlock, '语法不受当前 Mermaid 版本支持')
          continue
        }
        const id = `knowledge-diagram-${randomUuid().replaceAll('-', '')}-${index}`
        const { svg } = scratch
          ? await mermaid.render(id, definition, scratch)
          : await mermaid.render(id, definition)
        const parsed = parseSvgMarkup(embedded ? sanitizeViewerHtml(svg, 'diagram') : svg)
        if (!parsed) {
          noteDiagramFailure(owner, sourceBlock, '生成的图形无法解析')
          continue
        }
        parsed.setAttribute('data-mermaid-source', definition)
        sourceBlock?.replaceWith(owner.importNode(parsed, true))
      } catch (cause) {
        noteDiagramFailure(owner, sourceBlock, cause instanceof Error ? cause.message : String(cause))
      }
    }
  } catch {
    /* A preview remains readable if the diagram module cannot load. */
  } finally {
    scratch?.remove()
  }
}

function parseSvgMarkup(markup: string): SVGSVGElement | null {
  const holder = document.createElement('template')
  holder.innerHTML = markup.trim()
  const element = holder.content.firstElementChild
  return element && element.localName === 'svg' ? (element as SVGSVGElement) : null
}

function noteDiagramFailure(doc: Document, sourceBlock: Element | null, reason: string): void {
  if (!sourceBlock || !sourceBlock.parentElement) return
  const note = doc.createElement('p')
  note.className = 'preview-diagram-failed'
  note.setAttribute('role', 'note')
  note.style.cssText =
    'margin:6px 0 14px;padding:8px 10px;border-left:3px solid #bf6b1d;' +
    'border-radius:4px;background:#fdf5e9;color:#7a4413;font-size:12px;line-height:1.6;'
  const detail = reason.trim().split('\n')[0].slice(0, 160)
  note.textContent = `图表未能渲染，已保留源码。原因：${detail || '未知错误'}`
  sourceBlock.after(note)
}
