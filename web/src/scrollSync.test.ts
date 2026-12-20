import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createScrollSyncController, elementScrollRatio, setElementScrollRatio } from './scrollSync'

describe('split-view synchronized scroll controller & workbench single-scroller CSS', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('syncs source -> preview continuously while suppressing echoed preview scroll events until release timeout', () => {
    const synced: Array<{ target: string; ratio: number }> = []
    const sync = createScrollSyncController((target, ratio) => { synced.push({ target, ratio }) }, 120)

    // Continuous source scrolling updates preview cleanly
    expect(sync.onScroll('source', 0.25)).toBe(true)
    expect(sync.onScroll('source', 0.5)).toBe(true)
    // Immediate echo from preview is ignored while source leads
    expect(sync.onScroll('preview', 0.48)).toBe(false)
    expect(synced).toEqual([
      { target: 'preview', ratio: 0.25 },
      { target: 'preview', ratio: 0.5 },
    ])

    // After release timeout, preview can take over as leader
    vi.advanceTimersByTime(121)
    expect(sync.onScroll('preview', 0.75)).toBe(true)
    expect(sync.onScroll('source', 0.74)).toBe(false)
    expect(synced[2]).toEqual({ target: 'source', ratio: 0.75 })

    // No-op syncNow (target already at requested ratio) does not lock the opposite side
    const noopSync = createScrollSyncController(() => false, 120)
    expect(noopSync.syncNow('preview', 0)).toBe(false)
    expect(noopSync.onScroll('source', 0.2)).toBe(true)
    noopSync.dispose()

    sync.dispose()
  })

  it('computes and updates element scroll ratios safely with threshold deadband', () => {
    const el = { scrollTop: 0, scrollHeight: 1000, clientHeight: 200 }
    expect(elementScrollRatio(el)).toBe(0)
    expect(setElementScrollRatio(el, 0.5)).toBe(true)
    expect(el.scrollTop).toBe(400)
    // Deadband <= 1px skips redundant writes
    expect(setElementScrollRatio(el, 400.5 / 800)).toBe(false)
    expect(elementScrollRatio({ scrollTop: 0, scrollHeight: 100, clientHeight: 200 })).toBe(0)
  })

  it('keeps CodeMirror .cm-scroller as the single active scroll container in style.css', () => {
    const css = readFileSync(resolve(__dirname, 'style.css'), 'utf8')
    expect(css).toMatch(/\.editor-area\s*\{[^}]*display:\s*flex;\s*flex-direction:\s*column;\s*overflow:\s*hidden;/i)
    expect(css).toMatch(/\.source-editor\s*\{[^}]*overflow:\s*hidden;/i)
    expect(css).toMatch(/\.source-editor\s+\.cm-scroller\s*\{[^}]*overflow:\s*auto\s*!important;/i)
  })
})
