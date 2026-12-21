// @vitest-environment node
import { createServer as httpServer } from 'node:http'
import { once } from 'node:events'
import { createServer } from 'vite'
import { expect, it, vi } from 'vitest'

it('keeps source and SPA routes in Vite while forwarding site links to Cairn', async () => {
  const api = httpServer((req, res) => res.end('proxied ' + req.url))
  api.listen(0, '127.0.0.1')
  await once(api, 'listening')
  try {
    const address = api.address()
    if (!address || typeof address === 'string') throw new Error('Missing test listener')
    vi.stubEnv('VITE_API_PROXY_TARGET', 'http://127.0.0.1:' + address.port)
    const vite = await createServer({
      configFile: 'vite.config.ts',
      server: { host: '127.0.0.1', port: 0, hmr: false, watch: null },
      optimizeDeps: { noDiscovery: true },
      logLevel: 'silent',
    })
    try {
      await vite.listen()
      const origin = vite.resolvedUrls!.local[0]
      const read = async (path: string) => {
        const response = await fetch(new URL(path, origin))
        expect(response.status).toBe(200)
        return response.text()
      }
      expect(await read('/src/main.ts')).toContain('createApp')
      for (const path of ['/welcome', '/login', '/sites', '/settings']) expect(await read(path)).toContain('/src/main.ts')
      for (const path of ['/s/demo/', '/p/link', '/pair-web', '/share/doc']) {
        expect(await read(path)).toBe('proxied ' + path)
      }
    } finally {
      await vite.close()
    }
  } finally {
    vi.unstubAllEnvs()
    api.close()
  }
}, 15000)
