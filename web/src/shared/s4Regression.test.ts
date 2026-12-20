import { afterEach, expect, it, vi } from 'vitest'
import { renderMermaidInDocument } from '../preview/mermaidRenderer'
import { commandKeys } from '../tasks/tasksApi'
import { RouteApplicationQueue } from '../workbench/routeApplication'
import { canToggleShare, shareStatus } from './shareState'

const mermaid = vi.hoisted(() => ({
  initialize: vi.fn(),
  parse: vi.fn(async () => true),
  render: vi.fn(async (id: string) => ({ svg: '<svg id="' + id + '"><text>Example</text></svg>' })),
}))
vi.mock('mermaid', () => ({ default: mermaid }))

afterEach(() => {
  vi.restoreAllMocks()
  vi.useRealTimers()
})

it('produces RFC 4122 version 4 command keys and reuses the key for an identical retry without randomUUID', () => {
  vi.spyOn(globalThis, 'crypto', 'get').mockReturnValue({ getRandomValues: crypto.getRandomValues.bind(crypto) } as Crypto)
  const keyFor = commandKeys()
  const endpoint = '/v1/projects/test/tasks'
  const body = { title: 'Local task' }
  const first = keyFor(endpoint, body)
  expect(first).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
  expect(keyFor(endpoint, { ...body })).toBe(first)
  expect(keyFor(endpoint, { title: 'Updated task' })).not.toBe(first)
})

it('renders multiple Mermaid diagrams without randomUUID', async () => {
  vi.spyOn(globalThis, 'crypto', 'get').mockReturnValue({ getRandomValues: crypto.getRandomValues.bind(crypto) } as Crypto)
  const root = document.createElement('div')
  root.innerHTML = '<pre class="mermaid">flowchart LR\n A--&gt;B</pre><pre class="mermaid">flowchart LR\n C--&gt;D</pre>'
  await renderMermaidInDocument(root)
  const diagrams = Array.from(root.querySelectorAll('svg[data-mermaid-source]'))
  expect(diagrams).toHaveLength(2)
  expect(diagrams[0]?.id).not.toBe(diagrams[1]?.id)
})

it('shows an expired paused share as expired and prevents resuming it', () => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-16T12:00:00Z'))
  const link = { expiresAt: '2026-12-16T12:00:01Z', pausedAt: '2026-12-16T11:00:00Z' }
  expect(shareStatus(link)).toBe('已暂停')
  expect(canToggleShare(link)).toBe(true)
  vi.advanceTimersByTime(1000)
  expect(shareStatus(link)).toBe('已过期')
  expect(canToggleShare(link)).toBe(false)
  expect(shareStatus({ ...link, disabledAt: '2026-12-16T12:00:01Z' })).toBe('已禁用')
})

it('invalidates an in-flight route and drops queued opens for an archived workspace', async () => {
  const queue = new RouteApplicationQueue()
  let finish!: () => void
  const pending = new Promise<void>(resolve => { finish = resolve })
  const applyOldResult = vi.fn()
  const queued = vi.fn()
  const fallback = vi.fn()
  const running = queue.apply(async generation => {
    await pending
    if (queue.isCurrent(generation)) applyOldResult()
  })
  await queue.apply(queued)
  queue.invalidate()
  await queue.apply(fallback)
  finish()
  await running
  expect(applyOldResult).not.toHaveBeenCalled()
  expect(queued).not.toHaveBeenCalled()
  expect(fallback).toHaveBeenCalledOnce()
})
