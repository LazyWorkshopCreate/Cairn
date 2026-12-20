import MarkdownIt from 'markdown-it'
import { markdownMathPlugin } from '../desktop/markdownMath'
import { markdownBreakTagPlugin } from '../preview/markdownBreakTag'
import { sanitizeHtmlWithDom } from '../preview/domSanitize'
import type { RichTextFormat } from './tasksApi'

const markdownEngine = new MarkdownIt({
  html: false,
  linkify: false,
  breaks: true,
})
  .use(markdownMathPlugin)
  .use(markdownBreakTagPlugin)

const ALLOWED_TAGS = new Set([
  'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
  'p', 'br', 'hr', 'blockquote', 'pre', 'code',
  'ul', 'ol', 'li', 'dl', 'dt', 'dd',
  'strong', 'b', 'em', 'i', 'u', 's', 'del', 'sub', 'sup',
  'span', 'div', 'a',
  'table', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td',
])

const ALLOWED_ATTRIBUTES = new Set(['href', 'title', 'colspan', 'rowspan', 'class'])

const FORBID_TAGS = [
  'script', 'style', 'iframe', 'object', 'embed', 'svg', 'math',
  'form', 'input', 'textarea', 'select', 'button',
  'link', 'meta', 'base', 'img', 'video', 'audio', 'source', 'picture',
  'frame', 'frameset', 'noscript', 'template',
]

const SAFE_MARKDOWN_CLASS = /^(?:math(?:-[a-z0-9-]+)?|language-[a-z0-9_-]+)$/i

function isSafeHttpsUrl(raw: string): boolean {
  try {
    return new URL(raw).protocol === 'https:'
  } catch {
    return false
  }
}

export function renderTaskRichHtml(
  source: string | null | undefined,
  format: RichTextFormat = 'markdown',
): string {
  const text = source ?? ''
  if (!text.trim()) return ''

  const effectiveFormat: RichTextFormat = format === 'html' ? 'html' : 'markdown'
  const rawHtml = effectiveFormat === 'html' ? text : markdownEngine.render(text)

  return sanitizeHtmlWithDom(rawHtml, {
    allowedTags: ALLOWED_TAGS,
    allowedAttributes: ALLOWED_ATTRIBUTES,
    forbidTags: FORBID_TAGS,
    allowAria: false,
    onPostProcess(container) {
      for (const el of Array.from(container.querySelectorAll('*'))) {
        if (effectiveFormat === 'html') {
          el.removeAttribute('class')
        } else if (el.hasAttribute('class')) {
          const safeClasses = (el.getAttribute('class') ?? '')
            .split(/\s+/)
            .filter(token => SAFE_MARKDOWN_CLASS.test(token))
          if (safeClasses.length) el.setAttribute('class', safeClasses.join(' '))
          else el.removeAttribute('class')
        }
      }

      for (const anchor of Array.from(container.querySelectorAll('a'))) {
        const href = (anchor.getAttribute('href') ?? '').trim()
        if (href && isSafeHttpsUrl(href)) {
          anchor.setAttribute('href', href)
          anchor.setAttribute('rel', 'noopener noreferrer')
          anchor.setAttribute('target', '_blank')
        } else {
          anchor.removeAttribute('href')
          anchor.removeAttribute('rel')
          anchor.removeAttribute('target')
        }
      }
    },
  })
}
