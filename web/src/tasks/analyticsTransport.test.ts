import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, postAnalyticsReadonly } from '../api'
import { desktopRaw } from '../desktop/bridge'
import { isDesktopShell } from '../platform'

vi.mock('../platform', () => ({ isDesktopShell: vi.fn(() => false) }))
vi.mock('../desktop/bridge', () => ({ desktopRaw: vi.fn() }))
const path = '/v1/projects/all/analytics/reports/preview'
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body),
  { status, headers: { 'Content-Type': 'application/json' } })
afterEach(() => { vi.unstubAllGlobals(); vi.clearAllMocks(); vi.mocked(isDesktopShell).mockReturnValue(false) })

describe('read-only analytics transport', () => {
  it('uses browser antiforgery for preview and drilldown POST requests', async () => {
    const fetch = vi.fn(async (url: string, _init?: RequestInit) => url.endsWith('/csrf') ? json({ csrfToken: 'csrf' }) : json({ ok: true }))
    vi.stubGlobal('fetch', fetch)
    const drill = path.replace('preview', 'drilldown')
    await postAnalyticsReadonly(path, { spec: {} })
    await postAnalyticsReadonly(drill, { groupKey: {} })
    const write = path.replace('/preview', '')
    await expect(postAnalyticsReadonly(write, {})).rejects.toThrow()
    await expect(postAnalyticsReadonly('https://other.test' + path, {})).rejects.toThrow()
    await api(write, { method: 'POST', body: '{}' })
    expect(fetch.mock.calls.map(call => call[0])).toEqual(['/v1/auth/csrf', path, '/v1/auth/csrf', drill, '/v1/auth/csrf', write])
    for (const index of [1, 3, 5]) {
      const init = fetch.mock.calls[index]![1]!
      expect(new Headers(init.headers).get('X-CSRF-TOKEN')).toBe('csrf')
    }
  })
  it('uses the online device transport in Desktop and preserves service errors', async () => {
    vi.mocked(isDesktopShell).mockReturnValue(true)
    vi.mocked(desktopRaw).mockResolvedValue(json({ error: 'rerun_required' }, 409))
    const drill = path.replace('preview', 'drilldown')
    await expect(postAnalyticsReadonly(drill, {})).rejects.toMatchObject({ status: 409, error: 'rerun_required' })
    expect(desktopRaw).toHaveBeenCalledWith(drill, expect.objectContaining({ method: 'POST', networkOnly: true }))
  })
})
