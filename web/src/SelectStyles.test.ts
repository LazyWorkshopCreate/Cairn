import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const srcDir = resolve(__dirname)
const readSrc = (rel: string) => readFileSync(resolve(srcDir, rel), 'utf-8')

describe('Global <select> vertical alignment and chevron contract', () => {
  it('normalizes single-select controls globally with centered SVG chevron and no display:block', () => {
    const css = readSrc('style.css')
    expect(css).toContain('select:not([multiple])')
    expect(css).toMatch(/select:not\(\[multiple\]\)\s*\{[^}]*appearance:\s*none/i)
    expect(css).toMatch(/select:not\(\[multiple\]\)\s*\{[^}]*background-position:\s*right\s+8px\s+center/i)
    expect(css).toMatch(/select:not\(\[multiple\]\)\s*\{[^}]*padding:\s*0\s+26px\s+0\s+10px/i)
    expect(css).toMatch(/select:disabled\s*\{[^}]*background-color:/i)

    // Guard against Chromium display:block breaking native <select> internal layout
    const selectBlocks = [
      ...css.matchAll(/[^{}\n]*\bselect\b[^{}]*\{[^}]*\}/g),
    ].map(m => m[0])
    for (const block of selectBlocks) {
      expect(block).not.toMatch(/display:\s*block/i)
    }
  })

  it('prevents scoped select overrides from clobbering centered chevron with background shorthand or display:block', () => {
    const scopedFiles = [
      'McpTokenPanel.vue',
      'tasks/TaskPanel.vue',
      'tasks/RequirementPanel.vue',
      'tasks/AnalyticsCatalogView.vue',
      'tasks/TaskPaginationBar.vue',
      'tasks/ReportSpecEditor.vue',
      'tasks/TaskFormDialog.vue',
      'tasks/RequirementFormDialog.vue',
    ]

    for (const rel of scopedFiles) {
      const content = readSrc(rel)
      const styleMatch = content.match(/<style\b[^>]*>([\s\S]*?)<\/style>/g) ?? []
      const styles = styleMatch.join('\n')
      const selectRules = [
        ...styles.matchAll(/[^{}\n]*(?:\bselect\b|\.filter-select|\.page-size-select)[^{}]*\{[^}]*\}/g),
      ].map(m => m[0])
      expect(selectRules.length, `${rel} should have select style rules`).toBeGreaterThan(0)
      for (const rule of selectRules) {
        expect(rule, `${rel}: must not set display:block on <select>`).not.toMatch(/display:\s*block/i)
        expect(rule, `${rel}: must use background-color instead of background shorthand on <select>`).not.toMatch(
          /(?:^|[;{\s])background\s*:/i,
        )
      }
    }
  })
})
