import type MarkdownIt from 'markdown-it'
import type StateInline from 'markdown-it/lib/rules_inline/state_inline.mjs'

const SAFE_BREAK_TAG_PATTERN = /^<br[ \t]*\/?>/i

function parseSafeBreakTag(state: StateInline, silent: boolean): boolean {
  if (state.src.charCodeAt(state.pos) !== 0x3c /* < */) {
    return false
  }

  const match = SAFE_BREAK_TAG_PATTERN.exec(state.src.slice(state.pos, state.posMax))
  if (!match) {
    return false
  }

  if (!silent) {
    state.push('hardbreak', 'br', 0)
  }

  state.pos += match[0].length
  return true
}

/**
 * Registers attribute-less `<br>` / `<br/>` / `<br />` hardbreak parsing while leaving `html: false` intact.
 */
export function markdownBreakTagPlugin(md: MarkdownIt): void {
  md.inline.ruler.before('html_inline', 'safe_break_tag', parseSafeBreakTag)
}
