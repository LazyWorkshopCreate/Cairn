import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const srcDir = resolve(__dirname)
const readSrc = (rel: string) => readFileSync(resolve(srcDir, rel), 'utf-8')

describe('Workspace style audit regressions (v0.7.1 B2)', () => {

  it('defines global danger text-button styling, aligned site-link rows, and compact desktop dialog close buttons', () => {
    const css = readSrc('style.css')
    // Element Plus base styles load with the async workbench chunk, so theme overrides live in
    // element-overrides.css and are imported directly after element-plus/dist/index.css.
    const elementCss = readSrc('element-overrides.css')
    expect(css).toMatch(/\.text-button\.danger\s*\{[^}]*color:\s*var\(--danger\)/i)
    expect(css).toMatch(/\.site-link-row\s*\{[^}]*align-items:\s*start/i)
    expect(css).toMatch(/\.site-list-head\s+\.icon-button\s*\{[^}]*height:\s*var\(--control-height-icon\)/i)
    expect(css).toMatch(/\.admin-heading\s+\.primary-button,\s*\.admin-heading\s+\.secondary-button\s*\{[^}]*height:\s*30px/i)
    expect(elementCss).toMatch(/\.el-dialog__headerbtn\s*\{[^}]*width:\s*32px;\s*height:\s*32px;/i)
    expect(css).not.toMatch(/\.support-workbench\s+\.section-nav\b/)
  })

  it('unifies toolbar control heights across analytics, tasks, requirements, releases, and clamps Gantt edge ticks', () => {
    const analytics = readSrc('tasks/AnalyticsCatalogView.vue')
    const releases = readSrc('tasks/ReleaseLedgerView.vue')
    const gantt = readSrc('tasks/TaskGanttView.vue')

    expect(analytics).toMatch(/\.switch\s*\{[^}]*height:\s*var\(--ctrl-h,\s*30px\)/i)
    expect(releases).toMatch(/\.toolbar-input\s*\{[^}]*height:\s*var\(--ctrl-h,\s*30px\)/i)
    expect(gantt).toContain('axis-tick.is-last')
    expect(gantt).toMatch(/\.axis\s*\{[^}]*overflow:\s*hidden/i)
  })

})
