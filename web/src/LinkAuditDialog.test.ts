// @vitest-environment happy-dom
import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import { api } from './api'
import LinkAuditDialog from './LinkAuditDialog.vue'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('element-plus', async original => {
  const actual = await original<typeof import('element-plus')>()
  return {
    ...actual,
    ElDialog: defineComponent({
      props: { modelValue: Boolean, title: String },
      setup(props, { slots }) {
        return () => props.modelValue
          ? h('div', { role: 'dialog', 'aria-label': props.title }, [slots.default?.(), slots.footer?.()])
          : null
      },
    }),
  }
})

const request = vi.mocked(api)
let app: App | undefined

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  request.mockReset()
})

it('scans workspace and node scopes, switches tabs, handles truncation and emits open-node', async () => {
  const opened: { workspaceId: string; nodeId: string }[] = []
  request.mockResolvedValue({
    workspaceId: 'ws-1',
    scope: 'workspace',
    rootNodeId: null,
    scannedDocuments: 3,
    totalLinksChecked: 5,
    validLinkCount: 2,
    brokenLinkCount: 3,
    truncated: true,
    unreadableNodes: [{ nodeId: 'bad-1', path: 'docs/bad.md', reason: 'blob_missing' }],
    brokenLinks: [{
      sourceNodeId: 'doc-1',
      sourcePath: 'docs/guide.md',
      linkKind: 'link',
      rawTarget: '../missing.md',
      resolvedPath: 'missing.md',
      reason: 'target_not_found',
    }],
    validLinks: [{
      sourceNodeId: 'doc-1',
      sourcePath: 'docs/guide.md',
      linkKind: 'link',
      rawTarget: './ok.md',
      targetWorkspaceId: 'ws-2',
      targetNodeId: 'doc-2',
      targetPath: 'ok.md',
    }],
    backlinks: [{
      targetNodeId: 'doc-2',
      targetPath: 'ok.md',
      incomingCount: 1,
      sources: [{ sourceNodeId: 'doc-1', sourcePath: 'docs/guide.md' }],
    }],
  })

  const root = document.createElement('div')
  document.body.append(root)
  let exposed: { show: (ws: string, name?: string, node?: { id: string; kind: number }) => Promise<void> } | undefined
  const Host = defineComponent({
    setup() {
      return () => h(LinkAuditDialog, {
        ref: el => { exposed = el as unknown as typeof exposed },
        onOpenNode: (target: { workspaceId: string; nodeId: string }) => { opened.push(target) },
      })
    },
  })
  app = createApp(Host)
  app.mount(root)
  await exposed!.show('ws-1', '主知识库', { id: 'doc-1', kind: 1 })
  await nextTick()

  expect(request).toHaveBeenCalledWith('/v1/workspaces/ws-1/files/link-audit?includeValid=true&limit=200')
  expect(root.querySelector('[data-testid="audit-truncated"]')).toBeTruthy()
  expect(root.textContent).toContain('docs/guide.md')
  expect(root.textContent).toContain('目标不存在')

  root.querySelector<HTMLButtonElement>('[data-testid="audit-tab-valid"]')!.click()
  await nextTick()
  const buttons = [...root.querySelectorAll<HTMLButtonElement>('button')]
  buttons.find(b => b.textContent?.trim() === 'ok.md')!.click()
  expect(opened).toEqual([{ workspaceId: 'ws-2', nodeId: 'doc-2' }])

  await exposed!.show('ws-1', '主知识库', { id: 'doc-1', kind: 1 })
  await nextTick()
  root.querySelector<HTMLButtonElement>('[data-testid="audit-scope-node"]')!.click()
  await vi.waitFor(() =>
    expect(request).toHaveBeenCalledWith('/v1/workspaces/ws-1/files/link-audit?nodeId=doc-1&includeValid=true&limit=200'))
})

it('shows readable error when audit request fails', async () => {
  request.mockRejectedValue(new Error('network_down'))
  const root = document.createElement('div')
  document.body.append(root)
  let exposed: { show: (ws: string, name?: string) => Promise<void> } | undefined
  const Host = defineComponent({
    setup() {
      return () => h(LinkAuditDialog, { ref: el => { exposed = el as unknown as typeof exposed } })
    },
  })
  app = createApp(Host)
  app.mount(root)
  await exposed!.show('ws-1', '主知识库')
  await nextTick()
  expect(root.querySelector('[role="alert"]')?.textContent).toContain('network_down')
})
