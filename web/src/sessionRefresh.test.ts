import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const { desktopState, desktopRawMock } = vi.hoisted(() => ({
  desktopState: { shell: false },
  desktopRawMock: vi.fn()
}))

vi.mock('./platform', async importOriginal => {
  const actual = await importOriginal<typeof import('./platform')>()
  return {
    ...actual,
    isDesktopShell: () => desktopState.shell
  }
})

vi.mock('./desktop/bridge', async importOriginal => {
  const actual = await importOriginal<typeof import('./desktop/bridge')>()
  return {
    ...actual,
    desktopRaw: desktopRawMock
  }
})

import { advanceWebAuthBoundary, ApiError, api, onSessionExpired, prepareBrowserDraftWrite, raw, refreshWebSession } from './api'

describe('web session auto-refresh', () => {
  const originalFetch = globalThis.fetch

  beforeEach(() => {
    advanceWebAuthBoundary()
    desktopState.shell = false
    desktopRawMock.mockReset()
  })

  it.each([false, true])('isolates a new login refresh from a preceding 401 (new completes first: %s)', async newFirst => {
    const expired = vi.fn()
    const unsubscribe = onSessionExpired(expired)
    const pending: { resolve: (response: Response) => void; signal?: AbortSignal | null }[] = []
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (input.toString() === '/v1/auth/csrf') return new Response(JSON.stringify({ csrfToken: 'csrf' }))
      expect(input.toString()).toBe('/v1/auth/refresh')
      return new Promise<Response>(resolve => pending.push({ resolve, signal: init?.signal }))
    }) as typeof fetch

    try {
      const old = refreshWebSession()
      await vi.waitFor(() => expect(pending).toHaveLength(1))
      advanceWebAuthBoundary()
      const current = refreshWebSession()
      await vi.waitFor(() => expect(pending).toHaveLength(2))
      expect(pending[0]!.signal?.aborted).toBe(true)
      expect(pending[1]!.signal?.aborted).toBe(false)
      if (newFirst) {
        pending[1]!.resolve(new Response(null, { status: 200 }))
        expect(await current).toBe('refreshed')
      }
      pending[0]!.resolve(new Response(null, { status: 401 }))
      expect(await old).toBe('unavailable')
      if (!newFirst) {
        const joined = refreshWebSession()
        pending[1]!.resolve(new Response(null, { status: 200 }))
        expect(await current).toBe('refreshed')
        expect(await joined).toBe('refreshed')
      }
      expect(pending).toHaveLength(2)
      expect(expired).not.toHaveBeenCalled()
    } finally { unsubscribe() }
  })

  afterEach(() => {
    globalThis.fetch = originalFetch
  })

  it('dispatches an unload draft write with the token prepared while the editor was open', async () => {
    const paths: string[] = []
    const draft = '/v1/projects/project-1/tasks'
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = input.toString()
      paths.push(path)
      if (path === '/v1/auth/csrf') return new Response(JSON.stringify({ csrfToken: 'draft-csrf' }))
      expect(path).toBe(draft)
      expect(new Headers(init?.headers).get('X-CSRF-TOKEN')).toBe('draft-csrf')
      expect(init?.keepalive).toBe(true)
      return new Response(null, { status: 204 })
    }) as typeof fetch

    await Promise.all([prepareBrowserDraftWrite(), prepareBrowserDraftWrite()])
    await raw(draft, { method: 'POST', keepalive: true, body: '{}' })
    expect(paths).toEqual(['/v1/auth/csrf', draft])
  })

  it('single-flights concurrent 401 responses and fetches a fresh authenticated CSRF token before retrying mutations', async () => {
    let csrfSeq = 0
    let refreshCalls = 0
    let mutationCsrfTokens: string[] = []
    let meAttempts = 0
    let createAttempts = 0

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      const headers = new Headers(init?.headers)
      if (url === '/v1/auth/csrf') {
        csrfSeq += 1
        return new Response(JSON.stringify({ csrfToken: `csrf-${csrfSeq}` }), {
          status: 200,
          headers: { 'content-type': 'application/json' }
        })
      }
      if (url === '/v1/auth/refresh') {
        refreshCalls += 1
        expect(headers.get('X-CSRF-TOKEN')).toMatch(/^csrf-/)
        return new Response(JSON.stringify({ sessionExpiresAt: '2026-11-15T00:00:00Z' }), {
          status: 200,
          headers: { 'content-type': 'application/json' }
        })
      }
      if (url === '/v1/auth/me') {
        meAttempts += 1
        if (meAttempts === 1) return new Response(null, { status: 401 })
        return new Response(JSON.stringify({ id: 'u1', displayName: 'LocalOwner', defaultWorkspaceId: 'w1' }), {
          status: 200,
          headers: { 'content-type': 'application/json' }
        })
      }
      if (url === '/v1/workspaces') {
        createAttempts += 1
        mutationCsrfTokens.push(headers.get('X-CSRF-TOKEN') ?? '')
        if (createAttempts === 1) return new Response(null, { status: 401 })
        return new Response(JSON.stringify({ id: 'ws-new' }), {
          status: 201,
          headers: { 'content-type': 'application/json' }
        })
      }
      throw new Error(`unexpected url: ${url}`)
    }) as typeof fetch

    const [me, ws] = await Promise.all([
      api<{ id: string }>('/v1/auth/me'),
      api<{ id: string }>('/v1/workspaces', { method: 'POST', body: JSON.stringify({ name: 'test' }) })
    ])

    expect(me.id).toBe('u1')
    expect(ws.id).toBe('ws-new')
    expect(refreshCalls).toBe(1)
    expect(mutationCsrfTokens).toHaveLength(2)
    expect(mutationCsrfTokens[0]).not.toBe(mutationCsrfTokens[1])
  })

  it('notifies session-expired listeners when refresh is rejected with 401', async () => {
    const expired = vi.fn()
    const unsubscribe = onSessionExpired(expired)

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/v1/auth/csrf') {
        return new Response(JSON.stringify({ csrfToken: 'csrf-1' }), { status: 200 })
      }
      if (url === '/v1/auth/refresh') {
        return new Response(JSON.stringify({ error: 'session_revoked' }), { status: 401 })
      }
      if (url === '/v1/workspaces') {
        return new Response(null, { status: 401 })
      }
      throw new Error(`unexpected url: ${url}`)
    }) as typeof fetch

    await expect(api('/v1/workspaces')).rejects.toBeInstanceOf(ApiError)
    expect(expired).toHaveBeenCalledTimes(1)
    unsubscribe()
  })

  it('preserves session without notifying expiry when refresh returns 503', async () => {
    const expired = vi.fn()
    const unsubscribe = onSessionExpired(expired)

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/v1/auth/csrf') {
        return new Response(JSON.stringify({ csrfToken: 'csrf-1' }), { status: 200 })
      }
      if (url === '/v1/auth/refresh') {
        return new Response(null, { status: 503 })
      }
      throw new Error(`unexpected url: ${url}`)
    }) as typeof fetch

    const outcome = await refreshWebSession()
    expect(outcome).toBe('unavailable')
    expect(expired).not.toHaveBeenCalled()
    unsubscribe()
  })

  it('does not auto-refresh auth challenge or refresh endpoints themselves on 401', async () => {
    let calls = 0
    globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
      calls += 1
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/v1/auth/csrf') return new Response(JSON.stringify({ csrfToken: 'c' }), { status: 200 })
      return new Response(null, { status: 401 })
    }) as typeof fetch

    const resp = await raw('/v1/auth/pairing-codes/redeem-web', { method: 'POST', body: '{}' })
    expect(resp.status).toBe(401)
    expect(calls).toBe(2) // csrf + challenges only, no /refresh
  })
})
