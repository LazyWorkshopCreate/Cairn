import type MarkdownIt from 'markdown-it'
import type StateBlock from 'markdown-it/lib/rules_block/state_block.mjs'
import type StateInline from 'markdown-it/lib/rules_inline/state_inline.mjs'

function isEscaped(src: string, pos: number): boolean {
  let backslashes = 0
  for (let i = pos - 1; i >= 0 && src.charCodeAt(i) === 0x5c /* \ */; i--) {
    backslashes++
  }
  return backslashes % 2 === 1
}

function isWhitespaceCode(code: number): boolean {
  return code === 0x20 || code === 0x09 || code === 0x0a || code === 0x0d
}

const CURRENCY_OPENER_PATTERN = /^\d+(?:[.,]\d+)?(?:$|[\s,.;:!?，。；：！？、）)])/

function parseMathInline(state: StateInline, silent: boolean): boolean {
  const start = state.pos
  const src = state.src
  if (src.charCodeAt(start) !== 0x24 /* $ */ || isEscaped(src, start)) return false

  const isDouble = start + 1 < state.posMax && src.charCodeAt(start + 1) === 0x24
  const openLen = isDouble ? 2 : 1
  const contentStart = start + openLen
  if (contentStart >= state.posMax) return false
  if (!isDouble) {
    if (isWhitespaceCode(src.charCodeAt(contentStart))) return false
    if (CURRENCY_OPENER_PATTERN.test(src.slice(contentStart, state.posMax))) return false
  }

  let match = -1
  for (let i = contentStart; i < state.posMax; i++) {
    const code = src.charCodeAt(i)
    if (code === 0x5c /* \ */) {
      i++
      continue
    }
    if (!isDouble && code === 0x0a && i + 1 < state.posMax && src.charCodeAt(i + 1) === 0x0a) {
      return false
    }
    if (code !== 0x24 /* $ */) continue
    if (isDouble) {
      if (i + 1 < state.posMax && src.charCodeAt(i + 1) === 0x24) {
        match = i
        break
      }
      continue
    }
    if (isWhitespaceCode(src.charCodeAt(i - 1))) continue
    const nextCode = i + 1 < state.posMax ? src.charCodeAt(i + 1) : -1
    if (nextCode >= 0x30 && nextCode <= 0x39 /* 0-9 */) continue
    match = i
    break
  }

  if (match < 0) return false
  const content = src.slice(contentStart, match)
  if (!content.trim()) return false

  if (!silent) {
    const token = state.push(isDouble ? 'math_inline_display' : 'math_inline', 'math', 0)
    token.markup = isDouble ? '$$' : '$'
    token.content = content.trim()
  }
  state.pos = match + openLen
  return true
}

function parseMathBlock(
  state: StateBlock,
  startLine: number,
  endLine: number,
  silent: boolean
): boolean {
  let pos = state.bMarks[startLine] + state.tShift[startLine]
  let max = state.eMarks[startLine]

  if (pos + 2 > max) return false
  if (state.src.slice(pos, pos + 2) !== '$$') return false

  pos += 2
  const firstLineTail = state.src.slice(pos, max)
  const trimmedTail = firstLineTail.trim()

  if (trimmedTail.endsWith('$$') && trimmedTail.length >= 2 && !isEscaped(trimmedTail, trimmedTail.length - 2)) {
    const inner = trimmedTail.slice(0, -2).trim()
    if (!silent) {
      const token = state.push('math_block', 'math', 0)
      token.block = true
      token.content = inner
      token.map = [startLine, startLine + 1]
      token.markup = '$$'
    }
    state.line = startLine + 1
    return true
  }

  if (trimmedTail.length > 0) return false
  if (silent) return true

  let nextLine = startLine + 1
  let closed = false
  let closingTail = ''
  for (; nextLine < endLine; nextLine++) {
    pos = state.bMarks[nextLine] + state.tShift[nextLine]
    max = state.eMarks[nextLine]
    if (pos < max && state.sCount[nextLine] < state.blkIndent) break
    const lineText = state.src.slice(pos, max).trim()
    if (lineText === '$$') {
      closed = true
      break
    }
    if (lineText.endsWith('$$') && !isEscaped(lineText, lineText.length - 2)) {
      closingTail = state.src.slice(pos, max).replace(/\$\$\s*$/, '')
      closed = true
      break
    }
  }

  const bodyLines = state.getLines(startLine + 1, nextLine, state.sCount[startLine], true)
  const content = (closingTail ? `${bodyLines}${closingTail}\n` : bodyLines).trimEnd()
  const oldParent = state.parentType
  const oldLineMax = state.lineMax
  state.parentType = 'container' as typeof state.parentType
  state.lineMax = nextLine

  const token = state.push('math_block', 'math', 0)
  token.block = true
  token.content = content
  token.map = [startLine, nextLine + (closed ? 1 : 0)]
  token.markup = '$$'

  state.parentType = oldParent
  state.lineMax = oldLineMax
  state.line = nextLine + (closed ? 1 : 0)
  return true
}

/**
 * 为桌面端离线 markdown-it 注册与服务端 Markdig 对齐的 `$...$` / `$$...$$` 公式规则。
 * 只产出纯文本转义后的 `<span class="math">` / `<div class="math">`，由外层 KaTeX 安全渲染。
 */
export function markdownMathPlugin(md: MarkdownIt): void {
  // 在 backticks 之后、emphasis 之前挂载行内规则：既保护行内代码中的 `$x$`，又防止数学下标 `_` 触发斜体。
  md.inline.ruler.before('emphasis', 'math_inline', parseMathInline)
  md.block.ruler.after('fence', 'math_block', parseMathBlock, {
    alt: ['paragraph', 'reference', 'blockquote', 'list']
  })
  md.renderer.rules.math_inline = (tokens, idx) =>
    `<span class="math">\\(${md.utils.escapeHtml(tokens[idx].content)}\\)</span>`
  md.renderer.rules.math_inline_display = (tokens, idx) =>
    `<span class="math">\\[${md.utils.escapeHtml(tokens[idx].content)}\\]</span>`
  md.renderer.rules.math_block = (tokens, idx) =>
    `<div class="math">\\[\n${md.utils.escapeHtml(tokens[idx].content)}\n\\]</div>\n`
}
