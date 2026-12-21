import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

function readLocalText(relPath: string): string {
  return readFileSync(fileURLToPath(new URL(relPath, import.meta.url)), 'utf8')
}

describe('compact workbench layout and dialogs', () => {
  it('defines compact 44px+ single-column rules for search chips, file share, site tabs, and dropdown items', () => {
    const mobileCss = readLocalText('./mobile.css')
    expect(mobileCss).toMatch(/\.mobile-search-scope-chip\s*\{[\s\S]*?min-height:\s*var\(--tap-min\);/)
    expect(mobileCss).toMatch(/\.mobile-fullscreen-dialog\s+\.site-dialog-tabs\s+button\s*\{[\s\S]*?min-height:\s*var\(--tap-min\);/)
    expect(mobileCss).toMatch(/\.mobile-fullscreen-dialog\s+\.file-share-form[\s\S]*?grid-template-columns:\s*1fr;/)
    expect(mobileCss).toMatch(/\.mobile-fullscreen-dialog\s+\.file-share-form\s+input:not\(\[type=checkbox\]\)[\s\S]*?height:\s*auto;/)
    expect(mobileCss).toMatch(/\.el-select-dropdown__item\s*\{[\s\S]*?min-height:\s*var\(--tap-min\);/)
  })

  it('wires fullscreen mobile dialogs and GlobalSearchDialog in WorkbenchView', () => {
    const src = readLocalText('../WorkbenchView.vue')
    const searchSrc = readLocalText('../shared/GlobalSearchDialog.vue')
    expect(src).toContain('conflictOpen" title="桌面同步与冲突"')
    expect(src).toContain('createOpen" title="新建文档"')
    expect(src).toContain('metadataOpen" title="人工信息"')
    expect(src).toContain('moveOpen" title="重命名"')
    expect(src).toContain('<GlobalSearchDialog')
    expect(src).toContain(':compact="isCompact"')
    const fullscreenBindings = src.match(/:fullscreen="isCompact" :class="\{ 'mobile-fullscreen-dialog': isCompact \}"/g) ?? []
    expect(fullscreenBindings.length).toBeGreaterThanOrEqual(4)
    expect(searchSrc).toContain(':fullscreen="isCompact"')
    expect(searchSrc).toContain('mobile-fullscreen-dialog')
    expect(searchSrc).toContain('role="tablist"')
    expect(searchSrc).toContain('min-height: var(--tap-min, 44px)')
  })



})
