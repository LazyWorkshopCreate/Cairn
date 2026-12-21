import { createApp, h, nextTick } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import HtmlInteractivePreview from './HtmlInteractivePreview.vue'
import DiscussionPanel from '../DiscussionPanel.vue'
import {
  clampPreviewHeight,
  HTML_PREVIEW_BRIDGE_CHANNEL,
  HTML_PREVIEW_MAX_HEIGHT,
  HTML_PREVIEW_MIN_HEIGHT,
  isValidSrcdocBridgeMessage,
  type HtmlPreviewMeta,
} from './htmlPreview'

async function flushUi(rounds = 6): Promise<void> {
  for (let i = 0; i < rounds; i++) {
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 5))
  }
}

describe('HTML interactive preview Scheme 1 (S02)', () => {
  const originalFetch = globalThis.fetch
  const cleanups: Array<() => void> = []

  afterEach(() => {
    for (const cleanup of cleanups.splice(0)) cleanup()
    globalThis.fetch = originalFetch
  })

  function mountComponent(renderFn: () => ReturnType<typeof h>): HTMLElement {
    const host = document.createElement('div')
    // Keep the host detached so happy-dom cannot navigate or synthesize iframe errors.
    // The delivery tests dispatch load/error explicitly.
    const app = createApp({ render: renderFn })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })
    return host
  }

  it('validates srcdoc bridge messages strictly by source, null origin, nonce, and clamped height', () => {
    const expectedWindow = {} as Window
    const otherWindow = {} as Window

    expect(clampPreviewHeight(42)).toBe(HTML_PREVIEW_MIN_HEIGHT)
    expect(clampPreviewHeight(99999)).toBe(HTML_PREVIEW_MAX_HEIGHT)
    expect(clampPreviewHeight(-10)).toBeNull()
    expect(clampPreviewHeight(Number.NaN)).toBeNull()

    expect(
      isValidSrcdocBridgeMessage(
        {
          source: otherWindow,
          origin: 'null',
          data: { channel: HTML_PREVIEW_BRIDGE_CHANNEL, nonce: 'n1', type: 'height', height: 500 },
        } as unknown as MessageEvent,
        expectedWindow,
        'n1',
      ),
    ).toBeNull()

    expect(
      isValidSrcdocBridgeMessage(
        {
          source: expectedWindow,
          origin: 'https://work.example.test',
          data: { channel: HTML_PREVIEW_BRIDGE_CHANNEL, nonce: 'n1', type: 'height', height: 500 },
        } as unknown as MessageEvent,
        expectedWindow,
        'n1',
      ),
    ).toBeNull()

    expect(
      isValidSrcdocBridgeMessage(
        {
          source: expectedWindow,
          origin: 'null',
          data: { channel: HTML_PREVIEW_BRIDGE_CHANNEL, nonce: 'wrong', type: 'height', height: 500 },
        } as unknown as MessageEvent,
        expectedWindow,
        'n1',
      ),
    ).toBeNull()

    expect(
      isValidSrcdocBridgeMessage(
        {
          source: expectedWindow,
          origin: 'null',
          data: { channel: HTML_PREVIEW_BRIDGE_CHANNEL, nonce: 'n1', type: 'height', height: 50000 },
        } as unknown as MessageEvent,
        expectedWindow,
        'n1',
      ),
    ).toEqual({
      channel: HTML_PREVIEW_BRIDGE_CHANNEL,
      nonce: 'n1',
      type: 'height',
      height: HTML_PREVIEW_MAX_HEIGHT,
    })
  })




  it.each(['iframe error', 'readiness timeout'] as const)('falls back exactly once after %s', async failure => {
    const meta: HtmlPreviewMeta = {
      workspaceId: 'ws', nodeId: 'node', revisionId: 'rev', isRestricted: false, scanState: 'complete',
      securityRiskLevel: 'none', securityCategories: [], securityFindings: [], hasRelativeAssets: false,
      resolvedAssetCount: 0, unresolvedAssetCount: 0, recommendedChannel: 'viewer_isolated',
      viewerAvailable: true, fallbackReason: null,
    }
    globalThis.fetch = vi.fn(async input => {
      const path = String(input)
      return Response.json(path.endsWith('/csrf') ? { csrfToken: 'test' }
        : { viewerEntryUrl: location.origin + '/v1/viewer/html-preview/test' })
    })
    vi.useFakeTimers()
    try {
      const fallback = vi.fn()
      const host = mountComponent(() => h(HtmlInteractivePreview, {
        workspaceId: 'ws', nodeId: 'node', meta, theme: 'light', onFallbackToAnnotated: fallback,
      }))
      await vi.advanceTimersByTimeAsync(0)
      const frame = host.querySelector('iframe')!
      expect(frame).not.toBeNull()
      if (failure === 'iframe error') frame.dispatchEvent(new Event('error'))
      else {
        frame.dispatchEvent(new Event('load'))
        await vi.advanceTimersByTimeAsync(7999)
        expect(fallback).not.toHaveBeenCalled()
        await vi.advanceTimersByTimeAsync(1)
      }
      await vi.advanceTimersByTimeAsync(8000)
      expect(fallback).toHaveBeenCalledExactlyOnceWith('delivery_failed')
      expect(host.querySelector('iframe')).toBeNull()
    } finally {
      vi.useRealTimers()
    }
  })

  it('links DiscussionPanel interactiveHtmlMode banner and thread click to requestAnnotatedView (S05)', async () => {
    const requests: Array<string | undefined> = []
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
      if (url.includes('/discussions')) {
        return new Response(
          JSON.stringify({
            items: [
              {
                id: 'thr-1',
                workspaceId: 'ws-1',
                nodeId: 'node-1',
                sourceRevisionId: 'rev-1',
                authorUserId: 'u-1',
                authorDisplayName: 'Tester',
                state: 'open',
                anchorState: 'anchored',
                quoteExcerpt: '摘要内容',
                anchor: {
                  kind: 'text_quote',
                  exact: '摘要内容',
                  prefix: '',
                  suffix: '',
                  start: 0,
                  end: 4,
                  blockKey: 'b0',
                  coordinateUnit: 'unicode-code-point',
                  normalizationProfile: 'kb-nt-v1',
                },
                resolvedStart: 0,
                resolvedEnd: 4,
                resolvedBlockStart: 0,
                resolvedBlockKey: 'b0',
                commentCount: 1,
                createdAt: '2026-12-01T00:00:00Z',
                updatedAt: '2026-12-01T00:00:00Z',
                version: 1,
                comments: [
                  {
                    id: 'c-1',
                    threadId: 'thr-1',
                    authorUserId: 'u-1',
                    authorDisplayName: 'Tester',
                    body: '核对此段',
                    createdAt: '2026-12-01T00:00:00Z',
                    deleted: false,
                    isOwn: true,
                    version: 1,
                  },
                ],
              },
            ],
            unresolvedCount: 1,
            orphanedCount: 0,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      return new Response('{}', { status: 404 })
    }) as typeof fetch

    const host = mountComponent(() =>
      h(DiscussionPanel, {
        workspaceId: 'ws-1',
        nodeId: 'node-1',
        revision: 'rev-1',
        compact: false,
        canModerate: false,
        offline: false,
        interactiveHtmlMode: true,
        pendingSelection: null,
        activeThreadId: 'thr-1',
        onRequestAnnotatedView: (threadId?: string) => requests.push(threadId),
      }),
    )

    await flushUi(8)
    const bannerBtn = host.querySelector<HTMLButtonElement>('.discussion-interactive-banner button')
    expect(bannerBtn).not.toBeNull()
    expect(bannerBtn?.textContent?.trim()).toBe('切回批注视图')
    bannerBtn?.click()
    await flushUi(2)
    expect(requests).toEqual(['thr-1'])

    const threadCard = host.querySelector<HTMLElement>('[data-thread-id="thr-1"]')
    expect(threadCard).not.toBeNull()
    threadCard?.click()
    await flushUi(2)
    expect(requests).toEqual(['thr-1', 'thr-1'])
  })
})
