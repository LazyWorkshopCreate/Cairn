import { beforeEach, describe, expect, it, vi } from 'vitest'

const invokeMock = vi.hoisted(() => vi.fn())
vi.mock('@tauri-apps/api/core', () => ({
  invoke: invokeMock
}))

import { consumeLocalWrite, desktopOffline, desktopRaw, updateDesktopConnectivity } from './bridge'
import { readSelectedNodeSource } from '../workbench/fileKind'

describe('desktopRaw offline write contract', () => {
  beforeEach(() => {
    invokeMock.mockReset()
    updateDesktopConnectivity('online')
  })

  it('keeps offline status across cached responses until a real network response arrives', async () => {
    for (const [responseSource, expected] of [
      ['offlineFallback', true], ['localPending', true], ['queuedLocalWrite', true], ['network', false], ['localPending', false]
    ] as const) {
      invokeMock.mockResolvedValueOnce({ status: 200, headers: {}, body: [], responseSource })
      await desktopRaw('/v1/workspaces/ws-1/files/tree')
      expect(desktopOffline()).toBe(expected)
    }
  })

  it('blocks offline manifests and ignores a late response after the browser cancels a read', async () => {
    const path = '/v1/workspaces/ws-1/sync/manifest'
    updateDesktopConnectivity('network_offline')
    await expect(desktopRaw(path, { networkOnly: true })).rejects.toThrow(/需要连接/)
    expect(invokeMock).not.toHaveBeenCalled()
    updateDesktopConnectivity('online')
    const scope = new AbortController()
    invokeMock.mockImplementationOnce(async () => {
      updateDesktopConnectivity('network_offline')
      scope.abort()
      return { status: 200, responseSource: 'network', headers: {}, body: [] }
    })
    await expect(desktopRaw(path, { networkOnly: true, signal: scope.signal })).rejects.toThrow()
    expect(desktopOffline()).toBe(true)
  })

  it('forwards network-only reads and never queues a network-only file write', async () => {
    invokeMock.mockRejectedValue(new Error('网络不可达'))
    await expect(desktopRaw('/v1/workspaces/ws-1/files/tree', { networkOnly: true })).rejects.toThrow()
    expect(invokeMock).toHaveBeenCalledWith('api_request', expect.objectContaining({ method: 'GET', networkOnly: true }))
    await expect(desktopRaw('/v1/workspaces/ws-1/files/doc', { networkOnly: true, method: 'PUT' })).rejects.toThrow()
    expect(invokeMock.mock.calls.every(([command]) => command === 'api_request')).toBe(true)
  })

  it('surfaces local 412 CAS conflicts without flagging a local write success', async () => {
    invokeMock
      .mockResolvedValueOnce({
        responseSource: 'queuedLocalWrite',
        status: 412,
        headers: { 'content-type': 'application/json' },
        body: Array.from(new TextEncoder().encode(JSON.stringify({ error: 'revision_conflict' })))
      })

    const response = await desktopRaw('/v1/workspaces/ws-1/files/a.md', {
      method: 'PUT',
      headers: { 'If-Match': '"stale"', 'Content-Type': 'text/markdown' },
      body: 'draft'
    })

    expect(response.status).toBe(412)
    expect(desktopOffline()).toBe(true)
    expect(consumeLocalWrite(response)).toBe(false)
    expect(invokeMock).toHaveBeenCalledExactlyOnceWith('api_request', expect.any(Object))
  })

  it('propagates queued write validation/conflict rejections instead of falling through silently', async () => {
    invokeMock
      .mockRejectedValueOnce('冲突：同一目录已有同名文件。')

    await expect(
      desktopRaw('/v1/workspaces/ws-1/files/a.md', {
        method: 'PUT',
        headers: { 'Content-Type': 'text/markdown' },
        body: 'draft'
      })
    ).rejects.toBe('冲突：同一目录已有同名文件。')

    expect(invokeMock).toHaveBeenCalledTimes(1)
  })

  it('sets consumeLocalWrite only when a queued write succeeds (2xx)', async () => {
    invokeMock
      .mockResolvedValueOnce({
        responseSource: 'queuedLocalWrite',
        status: 200,
        headers: { etag: '"revlocal"' },
        body: Array.from(new TextEncoder().encode('{"id":"n1","pendingSync":true}'))
      })

    const response = await desktopRaw('/v1/workspaces/ws-1/files/a.md', {
      method: 'PUT',
      headers: { 'If-None-Match': '*', 'Content-Type': 'text/markdown' },
      body: 'draft'
    })

    expect(response.status).toBe(200)
    invokeMock.mockResolvedValueOnce({ status: 200, headers: {}, body: [], responseSource: 'network' })
    const network = await desktopRaw('/v1/workspaces/ws-1/files/b.md', { method: 'PUT', body: 'other' })
    expect(consumeLocalWrite(network)).toBe(false)
    expect(consumeLocalWrite(response)).toBe(true)
    expect(consumeLocalWrite(response)).toBe(false)
  })

  it('serializes FormData bodies to multipart bytes with boundary for desktop CSV imports', async () => {
    invokeMock.mockResolvedValueOnce({
      status: 200,
      headers: { 'content-type': 'application/json' },
      body: Array.from(new TextEncoder().encode('{"ok":true}')),
      responseSource: 'network'
    })

    const form = new FormData()
    form.append('projectId', 'project-1')
    form.append(
      'file',
      new Blob([new TextEncoder().encode('name,email\n张三,zhang@example.test\n')], { type: 'text/csv' }),
      'users.csv'
    )

    const response = await desktopRaw('/v1/projects/project-1/tasks/attachments', {
      method: 'POST',
      body: form
    })

    expect(response.status).toBe(200)
    const payload = invokeMock.mock.calls[0]?.[1] as { headers: Record<string, string>; body: number[] }
    expect(payload.headers['content-type']).toMatch(/^multipart\/form-data; boundary=/)
    const decoded = new TextDecoder().decode(new Uint8Array(payload.body))
    expect(decoded).toContain('name="projectId"')
    expect(decoded).toContain('project-1')
    expect(decoded).toContain('张三,zhang@example.test')
  })

  it.each(['/v1/projects/example/tasks', '/v1/analytics/workload', '/v1/sites/example/settings'])(
    'marks %s online-only without sending an IPC mutation while offline', async (path) => {
      updateDesktopConnectivity('network_offline')
      await expect(desktopRaw(path, { method: 'POST' })).rejects.toThrow('需要连接')
      expect(invokeMock).not.toHaveBeenCalled()
    },
  )

  it('does not route non-file PUT requests through local_write when offline', async () => {
    invokeMock.mockRejectedValueOnce(new Error('网络不可达'))

    await expect(
      desktopRaw('/v1/workspaces/ws-1', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: '{"name":"x"}'
      })
    ).rejects.toThrow('网络不可达')

    expect(invokeMock).toHaveBeenCalledTimes(1)
  })

  it('retries a reused path through the network-only transport after a pending local revision (SOL-R3-04)', async () => {
    invokeMock.mockImplementation(async (_command: string, args: { networkOnly?: boolean }) => {
      if (args.networkOnly) {
        return {
          status: 200,
          headers: { etag: '"v-a"', 'x-cairn-node-id': 'node-a' },
          body: Array.from(new TextEncoder().encode('# authoritative A')),
          responseSource: 'network'
        }
      }
      // Reused path: the desktop still serves another node's pending local revision.
      return {
        status: 200,
        headers: { etag: '"v-local-b"', 'x-cairn-node-id': 'node-b' },
        body: Array.from(new TextEncoder().encode('# pending B')),
        responseSource: 'localPending'
      }
    })

    const cached = await readSelectedNodeSource(
      { kind: 1, path: 'docs/note.md' },
      'ws-1',
      desktopRaw,
      (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
      'node-a',
    )
    expect(cached).toMatchObject({ nodeIdMismatch: true, source: '' })

    const authoritative = await readSelectedNodeSource(
      { kind: 1, path: 'docs/note.md' },
      'ws-1',
      desktopRaw,
      (ws, path) => `/v1/workspaces/${ws}/files/${path}`,
      'node-a',
      { networkOnly: true },
    )
    expect(authoritative).toEqual({ etag: '"v-a"', source: '# authoritative A' })
    expect(invokeMock).toHaveBeenLastCalledWith('api_request', expect.objectContaining({
      method: 'GET', networkOnly: true,
    }))
  })
})
