import { describe, expect, it } from 'vitest'
import {
  RouteApplicationQueue,
  guardedRouteWrite,
  resolvedRoutePath,
} from './routeApplication'
import { collectPreviewImageMap } from './previewImages'

describe('Workbench route application queue (SOL-R2-04)', () => {
  it('re-runs the latest route instead of dropping it while A is still applying', async () => {
    const queue = new RouteApplicationQueue()
    const applied: string[] = []
    let releaseA: () => void = () => {}
    const gateA = new Promise<void>(resolve => { releaseA = resolve })

    const first = queue.apply(async generation => {
      applied.push('A:start')
      await gateA
      // A resumed after B arrived: its generation is stale, so it must not apply state.
      if (!queue.isCurrent(generation)) return
      applied.push('A:applied')
    })
    // B arrives while A awaits; apply() must queue it rather than return early forever.
    const second = queue.apply(async generation => {
      applied.push('B:start')
      if (!queue.isCurrent(generation)) return
      applied.push('B:applied')
    })
    expect(queue.isCurrent(1)).toBe(false)
    expect(queue.isCurrent(2)).toBe(true)

    releaseA()
    await Promise.all([first, second])

    expect(applied).toEqual(['A:start', 'B:start', 'B:applied'])
    expect(queue.hasPending()).toBe(false)
  })

  it('keeps draining when an application throws', async () => {
    const queue = new RouteApplicationQueue()
    const applied: string[] = []
    await queue.apply(async () => {
      applied.push('A')
      throw new Error('route failed')
    })
    await queue.apply(async generation => {
      if (queue.isCurrent(generation)) applied.push('B')
    })
    expect(applied).toEqual(['A', 'B'])
  })
})

describe('Workbench route guards (SOL-R3-05)', () => {
  it('does not clear or navigate after a folder confirmation that B superseded', async () => {
    const queue = new RouteApplicationQueue()
    const editor = { workspaceId: 'ws-a', nodeId: 'file-a' }
    const navigations: string[] = []
    let acceptConfirmation: (accept: boolean) => void = () => {}
    const confirmation = new Promise<boolean>(resolve => { acceptConfirmation = resolve })

    const first = queue.apply(async generation => {
      // A: deep link to a folder; waits on the unsaved-changes confirmation.
      const accepted = await confirmation
      if (!accepted || !queue.isCurrent(generation)) return
      // Superseded A must not clear B's editor or navigate to A's workspace.
      editor.workspaceId = ''
      editor.nodeId = ''
      navigations.push('A:workspace')
    })
    // B arrives while A's confirmation is still pending.
    const second = queue.apply(async generation => {
      if (!queue.isCurrent(generation)) return
      editor.workspaceId = 'ws-b'
      editor.nodeId = 'file-b'
      navigations.push('B:file')
    })

    acceptConfirmation(true)
    await Promise.all([first, second])

    expect(editor).toEqual({ workspaceId: 'ws-b', nodeId: 'file-b' })
    expect(navigations).toEqual(['B:file'])
  })

  it('turns a queued restore callback superseded by B into a no-op (no URL clobbering)', async () => {
    const queue = new RouteApplicationQueue()
    const writes: string[] = []
    let currentUrl = '/w/ws-b/files/file-b?path=docs/b.md'
    let chain: Promise<unknown> = Promise.resolve()
    const queueNavigation = (task: () => Promise<unknown>) => {
      chain = chain.then(task, task)
      return chain
    }

    const first = queue.apply(async generation => {
      // Queued restore from A: it re-checks the generation only when it executes.
      await queueNavigation(() => guardedRouteWrite(
        () => !queue.isCurrent(generation),
        async () => {
          currentUrl = '/w/ws-a'
          writes.push('restore-a')
        },
      ))
    })
    const second = queue.apply(async generation => {
      if (!queue.isCurrent(generation)) return
      writes.push('open-b')
    })

    await Promise.all([first, second, chain])

    expect(writes).toEqual(['open-b'])
    expect(currentUrl).toBe('/w/ws-b/files/file-b?path=docs/b.md')
  })

  it('writes the canonical path resolved by a path-reuse retry, not the stale hint', () => {
    const hint = 'docs/note.md'
    // The retry resolved the intended node at its new canonical path.
    expect(resolvedRoutePath({ opened: true, path: 'archive/note.md' }, hint))
      .toBe('archive/note.md')
    // A failed or folder open never rewrites the hint.
    expect(resolvedRoutePath({ opened: false }, hint)).toBe(hint)
    expect(resolvedRoutePath({ opened: true }, hint)).toBe(hint)
  })
})

describe('preview image generation guard (SOL-R2-04)', () => {
  it('discards results that complete after the generation incremented', async () => {
    let current = 1
    let resolveBlob: (blob: Blob) => void = () => {}
    const pending = new Promise<Blob>(resolve => { resolveBlob = resolve })

    const load = collectPreviewImageMap({
      references: ['pic.png'],
      resolvePath: reference => reference,
      load: () => pending,
      isCurrent: () => current === 1,
      blobToDataUrl: async () => 'data:image/png;base64,AAAA',
    })

    // A newer document supersedes this refresh while the read is still in flight.
    current = 2
    resolveBlob(new Blob([new Uint8Array([1, 2, 3])]))

    expect(await load).toBeNull()
  })

  it('returns the completed map for the current generation only', async () => {
    const map = await collectPreviewImageMap({
      references: ['pic.png', 'logo.png'],
      resolvePath: reference => `docs/${reference}`,
      load: async path => new Blob([String(path.length)]),
      isCurrent: () => true,
      blobToDataUrl: async () => 'data:image/png;base64,AAAA',
    })
    expect(map).toEqual({
      'pic.png': 'data:image/png;base64,AAAA',
      'logo.png': 'data:image/png;base64,AAAA',
    })
  })
})
