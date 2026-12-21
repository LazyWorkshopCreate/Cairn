import { readdirSync, readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { createApp, defineComponent, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, raw } from '../api'
import { layoutState } from '../mobile/layout'
import SourceEditor from '../SourceEditor.vue'
import { renderTaskRichHtml } from './taskRichContent'
import RequirementDetailDialog from './RequirementDetailDialog.vue'
import TaskAttachmentView from './TaskAttachmentView.vue'
import TaskDetailDialog from './TaskDetailDialog.vue'
import TaskFormDialog from './TaskFormDialog.vue'
import TaskAttachmentsSection from './TaskAttachmentsSection.vue'
import TaskRichEditor from './TaskRichEditor.vue'
import TaskRichPreview from './TaskRichPreview.vue'
import TaskTagInput from './TaskTagInput.vue'
import type { AttachmentView, Detail } from './tasksApi'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
  raw: vi.fn(),
}))

const desktopMock = vi.hoisted(() => ({
  isDesktopShell: vi.fn(() => false),
  saveExport: vi.fn(async () => undefined),
  openExternal: vi.fn(async () => undefined),
}))

vi.mock('../platform', async original => ({
  ...await original<typeof import('../platform')>(),
  isDesktopShell: desktopMock.isDesktopShell,
}))
vi.mock('../desktop/bridge', async original => ({
  ...await original<typeof import('../desktop/bridge')>(),
  saveExport: desktopMock.saveExport,
  openExternal: desktopMock.openExternal,
}))
// Lightweight ElDialog stub that honors modelValue, class, width, fullscreen, and Escape handling.
vi.mock('element-plus', async () => {
  const { defineComponent, h, onMounted, onUnmounted } = await import('vue')
  return {
    ElDialog: defineComponent({
      name: 'ElDialog',
      inheritAttrs: false,
      props: {
        modelValue: { type: Boolean, default: true },
        title: { type: String, default: '' },
        width: { type: String, default: '' },
        fullscreen: { type: Boolean, default: false },
        closeOnPressEscape: { type: Boolean, default: true },
        beforeClose: { type: Function, default: undefined },
      },
      setup(props, { slots, attrs }) {
        const onKeydown = (e: KeyboardEvent) => {
          if (e.key === 'Escape' && props.modelValue && props.closeOnPressEscape) {
            if (props.beforeClose) props.beforeClose(() => {})
          }
        }
        onMounted(() => document.addEventListener('keydown', onKeydown))
        onUnmounted(() => document.removeEventListener('keydown', onKeydown))
        return () =>
          props.modelValue
            ? h(
                'section',
                {
                  role: 'dialog',
                  'aria-label': props.title || attrs['aria-label'],
                  'data-width': props.width,
                  'data-fullscreen': String(props.fullscreen),
                  class: ['el-dialog', attrs.class],
                },
                [slots.default?.(), slots.footer?.()],
              )
            : null
      },
    }),
  }
})

const apiMock = vi.mocked(api)
const rawMock = vi.mocked(raw)
const apps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp(defineComponent({ setup: () => render }))
  app.mount(root)
  apps.push(app)
  return root
}

async function flush(ticks = 6) {
  for (let i = 0; i < ticks; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

async function waitForEditor(ticks = 12) {
  for (let i = 0; i < ticks; i++) {
    await new Promise(resolve => setTimeout(resolve, 15))
    await nextTick()
  }
}

function button(root: ParentNode, text: string) {
  const found = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === text)
  if (!found) throw new Error('没有按钮 ' + text + ': ' + root.textContent)
  return found
}

const sampleAttachment: AttachmentView = {
  attachmentId: 'att-1',
  projectId: 'p1',
  fileName: 'bench-report.png',
  contentType: 'image/png',
  sizeBytes: 2048,
  sha256: 'a'.repeat(64),
  previewable: true,
  previewKind: 'image',
  contentPath: '/v1/projects/p1/tasks/attachments/att-1/content',
  previewPath: null,
  uploadedAt: '2026-11-19T02:00:00Z',
}

const sampleDetail: Detail = {
  projectId: 'p1',
  projectName: '核心后端',
  taskId: 't1',
  title: '超时保护改造',
  assigneeId: 'u1',
  assigneeDisplayName: '林晨',
  status: 'canceled',
  plannedStartDate: '2026-11-10',
  dueDate: '2026-11-18',
  latestProgress: '已确认撤销',
  version: 2,
  etag: '"task-t1-2"',
  isOverdue: false,
  needsReassignment: false,
  createdAt: '2026-11-10T01:00:00Z',
  updatedAt: '2026-11-18T02:00:00Z',
  webUrl: '/tasks/p1/t1',
  description: '## 目标\n\n支持 $a^2 + b^2 = c^2$ 公式。\n\n[外链](https://example.com)',
  descriptionFormat: 'markdown',
  tags: ['性能', '限流'],
  attachmentCount: 1,
  attachments: [sampleAttachment],
  createdBy: 'u2',
  createdByDisplayName: '周明',
  closedAt: '2026-11-18T03:00:00Z',
  closedBy: 'u1',
  closedByDisplayName: '林晨',
  closedChannel: 'web',
  cancelReason: '<p class="math forged">需求已合并至 <b>V3</b></p><script>alert(1)</script>',
  cancelReasonFormat: 'html',
  canWrite: true,
  references: [
    {
      referenceId: 'ref-1',
      kind: 'document',
      accessible: true,
      workspaceId: '10000000-0000-4000-8000-000000000001',
      nodeId: '10000000-0000-4000-8000-000000000002',
      name: '设计文档.md',
    },
  ],
}

beforeEach(() => {
  apiMock.mockReset()
  rawMock.mockReset()
  desktopMock.isDesktopShell.mockReturnValue(false)
  desktopMock.saveExport.mockReset()
})

afterEach(() => {
  for (const app of apps.splice(0)) app.unmount()
  document.body.replaceChildren()
  vi.restoreAllMocks()
})

describe('TV2-5 rich text security, editor compartments/fullscreen, attachments, and dialogs', () => {
  it('opens accessible requirement and task documents in a separate tab without closing the details', async () => {
    const [documentRef] = sampleDetail.references
    const close = vi.fn()
    apiMock.mockImplementation(async path => {
      if (path.includes('/requirements/')) {
        return {
          projectId: 'p1', requirementId: 'r1', title: '需求示例', tasks: [],
          summary: { totalTaskCount: 0, doneTaskCount: 0 },
          documentReferences: [documentRef, { ...documentRef, referenceId: 'restricted', accessible: false }],
        }
      }
      if (path.endsWith('/events')) return { items: [], nextBeforeVersion: null }
      return sampleDetail
    })
    const requirement = mount(() => h(RequirementDetailDialog, {
      requirementKey: { projectId: 'p1', requirementId: 'r1' }, revision: 0, onClose: close,
    }))
    const task = mount(() => h(TaskDetailDialog, {
      taskKey: { projectId: 'p1', taskId: 't1' }, revision: 0, meId: 'u1', onClose: close,
    }))
    await flush()
    for (const root of [requirement, task]) {
      const link = root.querySelector<HTMLAnchorElement>('a[href^="/knowledge/"]')
      expect(link?.getAttribute('href')).toBe(`/knowledge/${documentRef.workspaceId}/file/${documentRef.nodeId}`)
      expect(link?.target).toBe('_blank')
      expect(link?.rel).toBe('noopener noreferrer')
    }
    expect(requirement.querySelectorAll('a[href^="/knowledge/"]')).toHaveLength(1)
    expect(close).not.toHaveBeenCalled()
  })

  it('sanitizes XSS payloads, enforces https-only links, strips all class in HTML mode, and keeps only safe math/language classes in Markdown mode', () => {
    const htmlDirty = `
      <div class="math katex-html evil" onclick="alert(1)">
        <p title="safe">正文</p>
        <script>window.__xss = 1</script>
        <style>body{display:none}</style>
        <iframe src="https://evil.test"></iframe>
        <svg onload="alert(2)"></svg>
        <form action="https://evil.test"><input /><button>提交</button></form>
        <img src="x" onerror="alert(3)" />
        <a href="javascript:alert(4)">坏链接</a>
        <a href="http://insecure.example.com">非HTTPS</a>
        <a href="https://safe.example.com/doc">安全外链</a>
      </div>
    `
    const sanitizedHtml = renderTaskRichHtml(htmlDirty, 'html')
    expect(sanitizedHtml).not.toMatch(/<script|<style|<iframe|<svg|<form|<input|<button|<img|onclick|onerror|javascript:/i)
    expect(sanitizedHtml).not.toContain('class=')
    expect(sanitizedHtml).not.toContain('http://insecure.example.com')
    expect(sanitizedHtml).toContain('href="https://safe.example.com/doc"')
    expect(sanitizedHtml).toContain('rel="noopener noreferrer"')
    expect(sanitizedHtml).toContain('target="_blank"')

    const mdInput = '行内公式 $E = mc^2$ 与代码块：\n\n```ts\nconst x = 1\n```\n\n<script>alert(1)</script>\n\n[坏链](javascript:alert(1)) [非HTTPS](http://insecure.example.com) [安全](https://safe.example.com)'
    const sanitizedMd = renderTaskRichHtml(mdInput, 'markdown')
    expect(sanitizedMd).not.toContain('<script>')
    expect(sanitizedMd).not.toMatch(/href\s*=\s*["']?javascript:/i)
    expect(sanitizedMd).not.toContain('http://insecure.example.com')
    expect(sanitizedMd).toContain('href="https://safe.example.com"')
    expect(sanitizedMd).toContain('class="math')
    expect(sanitizedMd).toContain('class="language-ts"')

    const tableMd = '| 项目 | 说明 |\n| --- | --- |\n| 状态 | 第一行<br>第二行<br />第三行 <br onclick="alert(1)"> `<br>` |'
    const sanitizedTable = renderTaskRichHtml(tableMd, 'markdown')
    expect(sanitizedTable).toContain('第一行<br>\n第二行<br>\n第三行')
    expect(sanitizedTable).toContain('&lt;br onclick="alert(1)"&gt;')
    expect(sanitizedTable).toContain('<code>&lt;br&gt;</code>')
  })

  it('renders KaTeX formulas in TaskRichPreview for Markdown and handles plain-text legacy tasks', async () => {
    const root = mount(() =>
      h('div', [
        h(TaskRichPreview, { content: '公式测试：$x^2 + y^2 = z^2$', format: 'markdown' }),
        h(TaskRichPreview, { content: '纯文本旧任务\n第二行内容', format: undefined }),
      ]),
    )
    await vi.waitFor(() => {
      expect(root.querySelector('[data-math-rendered="true"]')).not.toBeNull()
    })
    expect(root.querySelector('.katex')).not.toBeNull()
    expect(root.textContent).toContain('纯文本旧任务')
    expect(root.textContent).toContain('第二行内容')
  })

  it('dynamically reconfigures SourceEditor language and readonly compartments and supports insertHtmlTag', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const content = ref('初始内容')
    const language = ref<'markdown' | 'html'>('markdown')
    const readonly = ref(false)
    const editorRef = ref<InstanceType<typeof SourceEditor> | null>(null)

    const root = mount(() =>
      h(SourceEditor, {
        ref: editorRef,
        modelValue: content.value,
        language: language.value,
        readonly: readonly.value,
        'onUpdate:modelValue': (v: string) => {
          content.value = v
        },
      }),
    )
    await waitForEditor()

    const host = root.querySelector<HTMLElement>('.source-editor')!
    expect(host.dataset.language).toBe('markdown')
    expect(host.dataset.readonly).toBe('false')

    // Switch to html dynamically without destroying editor
    const cmBefore = root.querySelector('.cm-editor')
    language.value = 'html'
    await flush()
    expect(host.dataset.language).toBe('html')
    expect(root.querySelector('.cm-editor')).toBe(cmBefore)

    editorRef.value?.insertHtmlTag('code')
    await flush()
    expect(content.value).toContain('<code>')

    // Toggle readonly dynamically -> edits blocked
    readonly.value = true
    await flush()
    expect(host.dataset.readonly).toBe('true')
    const beforeBlocked = content.value
    editorRef.value?.insertHtmlTag('div')
    await flush()
    expect(content.value).toBe(beforeBlocked)
  })

  it('enters TaskRichEditor fullscreen via single-instance Teleport and exits ONLY fullscreen on Esc without closing outer dialog', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const content = ref('初始草稿')
    const format = ref<'markdown' | 'html'>('markdown')
    const outerOpen = ref(true)
    const outerClosed = vi.fn(() => {
      outerOpen.value = false
    })

    const root = mount(() =>
      h(
        defineComponent({
          setup() {
            const onOuterEsc = (e: KeyboardEvent) => {
              if (e.key === 'Escape') outerClosed()
            }
            document.addEventListener('keydown', onOuterEsc)
            return () =>
              outerOpen.value
                ? h(TaskRichEditor, {
                    modelValue: content.value,
                    format: format.value,
                    contextLabel: '任务说明',
                    projectName: '核心后端',
                    taskTitle: '超时保护改造',
                    'onUpdate:modelValue': (v: string) => {
                      content.value = v
                    },
                    'onUpdate:format': (f: 'markdown' | 'html') => {
                      format.value = f
                    },
                  })
                : null
          },
        }),
      ),
    )
    await waitForEditor()
    const cmBefore = root.querySelector('.cm-editor')
    expect(cmBefore).not.toBeNull()

    // Enter fullscreen
    button(root, '全屏').click()
    await flush()

    // Fullscreen topbar shows 退出全屏 + 完成; toolbar below does NOT render a duplicate 退出全屏
    const exitBtns = Array.from(document.querySelectorAll('button')).filter(b => b.textContent?.trim() === '退出全屏')
    expect(exitBtns).toHaveLength(1)
    expect(button(document, '完成')).toBeTruthy()
    // Same CodeMirror DOM element moved via single-instance Teleport (preserves Undo stack!)
    expect(document.querySelector('.fullscreen-editor-slot .cm-editor')).toBe(cmBefore)

    // Press Escape -> Capture phase exits editor fullscreen and stops propagation so outer dialog stays open!
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    await flush()

    expect(outerClosed).not.toHaveBeenCalled()
    expect(outerOpen.value).toBe(true)
    expect(document.querySelector('.fullscreen-editor-slot')).toBeNull()
    expect(root.querySelector('.editor-inline-slot .cm-editor')).toBe(cmBefore)
  })

  it('mounts TaskFormDialog M2 as a wide drawer with collapsible attachments/references, tag input, attachment upload binding, and 412 conflict reread', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const saved = vi.fn()
    apiMock.mockImplementation(async (path, init) => {
      if (path.includes('assignees')) return { items: [{ id: 'u1', displayName: '林晨' }], nextCursor: null }
      if (path.includes('/tasks/tags')) return { items: [{ tag: '性能', count: 5 }] }
      if (init?.method === 'POST') return { projectId: 'p1', taskId: 'created-1' }
      return {}
    })
    rawMock.mockImplementation(async (path, init) => {
      if (path.includes('/tasks/attachments') && init?.method === 'POST') {
        expect((init as { networkOnly?: boolean }).networkOnly).toBe(true)
        return new Response(JSON.stringify(sampleAttachment), {
          status: 201,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(null, { status: 204 })
    })

    const root = mount(() =>
      h(TaskFormDialog, {
        mode: 'create',
        scope: 'p1',
        meId: 'u1',
        projects: [{ id: 'p1', name: '核心后端' }],
        onSaved: saved,
      }),
    )
    await flush()

    // Task form drawer leaves the workspace visible on desktop
    const dialog = root.querySelector<HTMLElement>('[role="dialog"]')!
    expect(dialog.classList.contains('task-form-dialog-wide')).toBe(true)
    expect(dialog.dataset.width).toBe('min(94vw, 720px)')

    // References section is collapsed by default in M2; clicking + Git expands it automatically
    expect(root.querySelector('.refs-body')).toBeNull()
    button(root, '+ Git').click()
    await flush()
    expect(root.querySelector('.refs-body')).not.toBeNull()
    expect(root.querySelector('.git-fields')).not.toBeNull()

    // Add tag via TaskTagInput
    const tagInput = root.querySelector<HTMLInputElement>('input[aria-label="任务标签"]')!
    tagInput.value = '#限流'
    tagInput.dispatchEvent(new Event('input', { bubbles: true }))
    tagInput.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
    await flush()
    expect(root.textContent).toContain('# 限流')

    // Upload a staged attachment
    const fileInput = root.querySelector<HTMLInputElement>('input[type="file"]')!
    const file = new File(['png-bytes'], 'bench-report.png', { type: 'image/png' })
    Object.defineProperty(fileInput, 'files', { value: [file], configurable: true })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(root.textContent).toContain('bench-report.png')

    // Fill title + dueDate and submit -> binds tags & attachmentIds
    const titleInput = root.querySelector<HTMLInputElement>('input[autofocus]')!
    titleInput.value = '压测验收'
    titleInput.dispatchEvent(new Event('input', { bubbles: true }))
    const dueInput = root.querySelector<HTMLInputElement>('input[name="dueDate"]')!
    dueInput.value = '2026-11-25'
    dueInput.dispatchEvent(new Event('input', { bubbles: true }))
    root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()

    const postCall = apiMock.mock.calls.find(([, init]) => init?.method === 'POST')!
    const body = JSON.parse(String(postCall[1]!.body))
    expect(body).toMatchObject({
      title: '压测验收',
      descriptionFormat: 'markdown',
      tags: ['限流'],
      attachmentIds: ['att-1'],
    })
    expect(saved).toHaveBeenCalledWith({ projectId: 'p1', taskId: 'created-1' })
  })

  it('handles 412 version conflict recovery cleanly in TaskFormDialog edit mode', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const saved = vi.fn()
    let patchAttempts = 0
    apiMock.mockImplementation(async (path, init) => {
      if (path.includes('assignees')) return { items: [{ id: 'u1', displayName: '林晨' }], nextCursor: null }
      if (init?.method === 'PATCH') {
        patchAttempts++
        if (patchAttempts === 1) throw new ApiError(412, 'version_conflict')
        return { projectId: 'p1', taskId: 't1' }
      }
      return { ...sampleDetail, status: 'in_progress', closedAt: null, version: 3, etag: '"task-t1-3"', title: '同事更新的标题' }
    })

    const openTask: Detail = { ...sampleDetail, status: 'in_progress', closedAt: null }
    const root = mount(() =>
      h(TaskFormDialog, {
        mode: 'edit',
        task: openTask,
        scope: 'p1',
        meId: 'u1',
        projects: [{ id: 'p1', name: '核心后端' }],
        onSaved: saved,
      }),
    )
    await flush()

    const titleInput = root.querySelector<HTMLInputElement>('input[autofocus]')!
    titleInput.value = '我的新标题'
    titleInput.dispatchEvent(new Event('input', { bubbles: true }))
    root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()

    expect(button(root, '读取最新版本以核对')).toBeTruthy()
    button(root, '读取最新版本以核对').click()
    await flush()
    expect(root.textContent).toContain('同事更新的标题')

    root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(patchAttempts).toBe(2)
    const secondHeaders = new Headers(apiMock.mock.calls.filter(([, init]) => init?.method === 'PATCH')[1]![1]!.headers)
    expect(secondHeaders.get('If-Match')).toBe('"task-t1-3"')
    expect(saved).toHaveBeenCalled()
  })

  it('previews html_sandbox iframe (without allow-scripts), text, and media Blob URL with URL.revokeObjectURL on switch and unmount', async () => {
    const createdUrls: string[] = []
    const revokedUrls: string[] = []
    const createSpy = vi.spyOn(URL, 'createObjectURL').mockImplementation(() => {
      const u = `blob:mock-${createdUrls.length + 1}`
      createdUrls.push(u)
      return u
    })
    const revokeSpy = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(u => {
      revokedUrls.push(String(u))
    })

    rawMock.mockImplementation(async (path, init) => {
      expect((init as { networkOnly?: boolean })?.networkOnly).toBe(true)
      if (path.includes('/preview')) {
        if (path.includes('att-html')) return new Response('<html><body><h1>安全报告</h1></body></html>', { status: 200 })
        return new Response('line 1\nline 2', { status: 200 })
      }
      return new Response(new Uint8Array([1, 2, 3]), { status: 200, headers: { 'Content-Type': 'video/mp4' } })
    })

    const current = ref<AttachmentView | null>({
      ...sampleAttachment,
      attachmentId: 'att-media',
      fileName: 'demo.mp4',
      contentType: 'video/mp4',
      previewKind: 'media',
      contentPath: '/v1/projects/p1/tasks/attachments/att-media/content',
      previewPath: null,
    })

    apiMock.mockImplementation(async (path, init) => {
      expect(init?.networkOnly).toBe(true)
      expect(path).toBe(`/v1/projects/p1/tasks/attachments/${current.value?.attachmentId}`)
      return current.value
    })
    const root = mount(() => h(TaskAttachmentView, {
      projectId: 'p1', attachmentId: current.value!.attachmentId,
    }))
    await flush()

    const video = root.querySelector<HTMLVideoElement>('video')
    expect(video).not.toBeNull()
    expect(video?.src).toBe('blob:mock-1')
    expect(createSpy).toHaveBeenCalledTimes(1)

    // Switch to html_sandbox -> revokes previous media Blob URL and renders sandboxed iframe without allow-scripts
    current.value = {
      ...sampleAttachment,
      attachmentId: 'att-html',
      fileName: 'explain.html',
      contentType: 'text/html',
      previewKind: 'html_sandbox',
      contentPath: '/v1/projects/p1/tasks/attachments/att-html/content',
      previewPath: '/v1/projects/p1/tasks/attachments/att-html/preview',
    }
    await flush()
    expect(revokedUrls).toContain('blob:mock-1')
    const iframe = root.querySelector<HTMLIFrameElement>('iframe.sandbox-frame')
    expect(iframe).not.toBeNull()
    expect(iframe?.getAttribute('sandbox')).toBe('allow-same-origin allow-popups allow-popups-to-escape-sandbox')
    expect(iframe?.getAttribute('sandbox')).not.toContain('allow-scripts')
    expect(iframe?.getAttribute('srcdoc')).toContain('安全报告')

    // Switch back to audio media and unmount -> revokes second Blob URL cleanly
    current.value = {
      ...sampleAttachment,
      attachmentId: 'att-audio',
      fileName: 'voice.mp3',
      contentType: 'audio/mpeg',
      previewKind: 'media',
      contentPath: '/v1/projects/p1/tasks/attachments/att-audio/content',
      previewPath: null,
    }
    await flush()
    expect(root.querySelector('audio')).not.toBeNull()

    apps.pop()!.unmount()
    expect(revokedUrls).toContain('blob:mock-2')
    expect(revokeSpy).toHaveBeenCalledTimes(2)
  })

  it('renders TaskDetailDialog M1 with rich description, sanitized rich cancelReason, collapsible attachments/references, and eventAttachments', async () => {
    apiMock.mockImplementation(async path => {
      if (path.endsWith('/events')) {
        return {
          items: [
            {
              version: 2,
              kind: 'progress',
              actorId: 'u1',
              actorDisplayName: '林晨',
              channel: 'web',
              at: '2026-11-18T02:30:00Z',
              note: '<h4>压测结果</h4><script>bad()</script>',
              noteFormat: 'html',
              eventAttachments: [
                {
                  ...sampleAttachment,
                  attachmentId: 'evt-att-1',
                  fileName: 'explain-analyze.html',
                  contentType: 'text/html',
                  previewKind: 'html_sandbox',
                  contentPath: '/v1/projects/p1/tasks/attachments/evt-att-1/content',
                  previewPath: '/v1/projects/p1/tasks/attachments/evt-att-1/preview',
                },
              ],
              changes: {
                fields: { tags: { from: ['性能'], to: ['性能', '限流'] } },
                addedReferences: [],
                removedReferences: [],
                addedAttachments: [],
                removedAttachments: [],
              },
            },
          ],
          nextBeforeVersion: null,
        }
      }
      return sampleDetail
    })

    const root = mount(() =>
      h(TaskDetailDialog, {
        taskKey: { projectId: 'p1', taskId: 't1' },
        revision: 0,
        meId: 'u1',
      }),
    )
    await flush()

    // Tags, rich description, rich cancel reason (sanitized, class stripped in html mode)
    expect(root.textContent).toContain('# 性能')
    expect(root.textContent).toContain('# 限流')
    expect(root.textContent).toContain('需求已合并至 V3')
    expect(root.innerHTML).not.toContain('<script>')
    expect(root.querySelector('.cancel-card .forged')).toBeNull()
    // Collapsible task attachments & event attachments
    expect(root.textContent).toContain('bench-report.png')
    expect(root.textContent).toContain('explain-analyze.html')
    const attachmentLinks = Array.from(root.querySelectorAll<HTMLAnchorElement>('a[href*="/attachments/"]'))
    expect(attachmentLinks.map(link => link.getAttribute('href'))).toEqual([
      '/tasks/p1/attachments/att-1', '/tasks/p1/attachments/evt-att-1',
    ])
    expect(attachmentLinks.every(link => link.target === '_blank' && link.rel === 'noopener noreferrer')).toBe(true)
    expect(root.textContent).toContain('设计文档.md')
    expect(root.textContent).toContain('标签：#性能 → #性能、#限流')
  })

  it.each([403, 404])('clears the standalone preview when returning to a tab after HTTP %s', async status => {
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false)
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:attachment')
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    apiMock.mockResolvedValueOnce(sampleAttachment).mockRejectedValueOnce(new ApiError(status, 'not_found'))
    rawMock.mockResolvedValueOnce(new Response(new Uint8Array([137, 80, 78, 71]), {
      headers: { 'Content-Type': 'image/png' },
    }))
    const root = mount(() => h(TaskAttachmentView, { projectId: 'p1', attachmentId: 'att-1' }))
    await flush()
    expect(root.querySelector<HTMLImageElement>('.stage-image img')?.src).toBe('blob:attachment')
    document.dispatchEvent(new Event('visibilitychange'))
    await flush()
    expect(root.querySelector('.stage-image img')).toBeNull()
    expect(root.textContent).not.toContain(sampleAttachment.fileName)
    expect(root.querySelector('[role="alert"]')).not.toBeNull()
    expect(revoke).toHaveBeenCalledWith('blob:attachment')
  })

  it('shows a download action in the standalone tab for an attachment without inline preview', async () => {
    apiMock.mockResolvedValue({ ...sampleAttachment, fileName: 'report.pdf', previewKind: 'none', previewable: false })
    const root = mount(() => h(TaskAttachmentView, { projectId: 'p1', attachmentId: 'att-1' }))
    await flush()
    expect(root.querySelector('h1')?.textContent).toBe('report.pdf')
    expect(button(root, '下载附件')).not.toBeNull()
    expect(rawMock).not.toHaveBeenCalled()
  })

  it('applies .is-compact on TaskTagInput under compact layout and enforces 44px touch targets and 16px input font', async () => {
    const prevLevel = layoutState.level
    apiMock.mockImplementation(async () => ({ items: [{ tag: '稳定性', count: 4 }] }))
    try {
      layoutState.level = 'compact'
      const tags = ref(['性能'])
      const root = mount(() =>
        h(TaskTagInput, {
          modelValue: tags.value,
          scope: 'p1',
          'onUpdate:modelValue': (next: string[]) => {
            tags.value = next
          },
        }),
      )
      await flush()

      const tagRoot = root.querySelector<HTMLElement>('.tag-input-root')!
      expect(tagRoot.classList.contains('is-compact')).toBe(true)

      const input = root.querySelector<HTMLInputElement>('.tag-text-input')!
      input.dispatchEvent(new Event('focus'))
      await flush()
      expect(root.querySelector('.tag-drop-item')).not.toBeNull()

      const tagInputSource = readFileSync(resolve(__dirname, 'TaskTagInput.vue'), 'utf8')
      expect(tagInputSource).not.toMatch(/:global\(\[data-layout=/)
      expect(tagInputSource).toMatch(/\.tag-input-root\.is-compact\s+\.tag-remove[\s\S]*?min-height:\s*var\(--tap-min,\s*44px\)/)
      expect(tagInputSource).toMatch(/\.tag-input-root\.is-compact\s+\.tag-drop-item[\s\S]*?min-height:\s*var\(--tap-min,\s*44px\)/)
      expect(tagInputSource).toMatch(/\.tag-input-root\.is-compact\s+\.tag-text-input[\s\S]*?min-height:\s*var\(--tap-min,\s*44px\)[\s\S]*?font-size:\s*var\(--mobile-font-body,\s*16px\)/)

      const taskPanelSource = readFileSync(resolve(__dirname, 'TaskPanel.vue'), 'utf8')
      expect(taskPanelSource).not.toMatch(/:global\(\[data-layout=/)
      expect(taskPanelSource).toMatch(/\.filter-sheet-form\.is-compact\s+\.tag-selected-chip[\s\S]*?min-height:\s*var\(--tap-min,\s*44px\)/)
    } finally {
      layoutState.level = prevLevel
    }
  })

  it('renders full-width requirement link, and uses centered SVG disclosure chevrons', async () => {
    const reqTitle = '整理发布记录并关联知识库'
    apiMock.mockImplementation(async path => {
      if (path.endsWith('/events')) return { items: [], nextBeforeVersion: null }
      if (path.includes('/ci-tests/statistics')) return { runs: 0, reportedRuns: 0, runsWithDenominator: 0, total: null, passed: null, failed: null, errors: null, skipped: null, passRate: null }
      return { ...sampleDetail, requirementId: 'req-1', requirementTitle: reqTitle }
    })

    const root = mount(() =>
      h(TaskDetailDialog, {
        taskKey: { projectId: 'p1', taskId: 't1' },
        revision: 0,
        meId: 'u1',
      }),
    )
    await flush()

    // 1. Requirement button fills the full grid row
    const reqItem = root.querySelector('.meta-grid .meta-item.meta-item-full')
    expect(reqItem).not.toBeNull()
    const reqBtn = reqItem!.querySelector<HTMLButtonElement>('button.meta-req-link')
    expect(reqBtn?.textContent?.trim()).toBe(reqTitle)

    const refsCard = Array.from(root.querySelectorAll('.collapsible-card')).find(el =>
      el.querySelector('.collapse-toggle')?.textContent?.includes('关联资料'),
    )!
    expect(refsCard).toBeTruthy()

    // 3. Disclosure chevrons in 关联资料 and 任务附件 use centered SVGs
    const refsChevron = refsCard.querySelector('.collapse-toggle .chevron')!
    expect(refsChevron.classList.contains('expanded')).toBe(true)
    expect(refsChevron.querySelector('svg')).not.toBeNull()

    const attChevron = root.querySelector('.attachments-box .collapse-toggle .chevron')!
    expect(attChevron.classList.contains('expanded')).toBe(true)
    expect(attChevron.querySelector('svg')).not.toBeNull()

    refsCard.querySelector<HTMLButtonElement>('.collapse-toggle')!.click()
    await flush()
    expect(refsChevron.classList.contains('expanded')).toBe(false)
    expect(refsCard.querySelector('.collapsible-body')).toBeNull()

    refsCard.querySelector<HTMLButtonElement>('.collapse-toggle')!.click()
    await flush()
    expect(refsCard.querySelector('.collapsible-body')).not.toBeNull()
  })

  it('replaces all raw ⌄ disclosure glyphs across web/src with flex-centered inline SVG chevrons', () => {
    const srcRoot = resolve(__dirname, '..')
    const vueFiles: string[] = []
    const walk = (dir: string) => {
      for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = join(dir, entry.name)
        if (entry.isDirectory()) walk(full)
        else if (entry.name.endsWith('.vue')) vueFiles.push(full)
      }
    }
    walk(srcRoot)
    expect(vueFiles.length).toBeGreaterThan(0)

    for (const file of vueFiles) {
      expect(readFileSync(file, 'utf8'), `${file} must not contain raw ⌄ glyph`).not.toContain('⌄')
    }

    const detailSrc = readFileSync(resolve(__dirname, 'TaskDetailDialog.vue'), 'utf8')
    expect(detailSrc).toMatch(/\.meta-item-full\s*\{\s*grid-column:\s*1\s*\/\s*-1;/)
    expect(detailSrc).toMatch(/\.meta-req-link\s*\{[\s\S]*?width:\s*100%;/)

    for (const rel of [
      'TaskDetailDialog.vue',
      'TaskAttachmentsSection.vue',
      'TaskReferencesEditor.vue',
      'TaskGanttView.vue',
    ]) {
      const src = readFileSync(resolve(__dirname, rel), 'utf8')
      expect(src, `${rel} should render inline <svg> chevron`).toContain('<svg viewBox="0 0 12 12"')
      expect(src, `${rel} should flex-center chevron`).toMatch(
        /\.(?:chevron|group-chevron)\s*\{[^}]*display:\s*inline-flex;[^}]*align-items:\s*center;[^}]*justify-content:\s*center;/s,
      )
    }

    const workbenchSrc = readFileSync(resolve(srcRoot, 'WorkbenchView.vue'), 'utf8')
    expect(workbenchSrc).toMatch(/class="workspace-chevron"[^>]*>\s*<svg\b/)
    const styleCss = readFileSync(resolve(srcRoot, 'style.css'), 'utf8')
    expect(styleCss).not.toContain('⌄')
    expect(styleCss).toMatch(/\.workspace-chevron\s*\{[^}]*display:\s*grid;[^}]*place-items:\s*center;/i)
  })

  it('does not render redundant footer 关闭 buttons in ElDialog footers across web/src', () => {
    const srcRoot = resolve(__dirname, '..')
    const walk = (dir: string, acc: string[] = []): string[] => {
      for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = join(dir, entry.name)
        if (entry.isDirectory()) walk(full, acc)
        else if (entry.name.endsWith('.vue')) acc.push(full)
      }
      return acc
    }
    for (const file of walk(srcRoot)) {
      const src = readFileSync(file, 'utf8')
      const footers = src.match(/<template\s+#footer>[\s\S]*?<\/template>/g) ?? []
      for (const footer of footers) {
        expect(footer, `${file} footer must not contain redundant 关闭 button`).not.toMatch(/>\s*关闭\s*<\/button>/)
      }
    }
  })

  it('opens the shared preview from task, event, and still-active change attachments with group/all scopes', async () => {
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:preview-image')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const eventAttachment: AttachmentView = {
      ...sampleAttachment,
      attachmentId: 'evt-att-1',
      fileName: 'explain-analyze.html',
      contentType: 'text/html',
      previewKind: 'html_sandbox',
      contentPath: '/v1/projects/p1/tasks/attachments/evt-att-1/content',
      previewPath: '/v1/projects/p1/tasks/attachments/evt-att-1/preview',
    }
    apiMock.mockImplementation(async path => {
      if (path.endsWith('/events')) {
        return {
          items: [{
            version: 2,
            kind: 'progress',
            actorId: 'u1',
            channel: 'web',
            at: '2026-11-18T02:30:00Z',
            eventAttachments: [eventAttachment],
            changes: {
              fields: {},
              addedReferences: [],
              removedReferences: [],
              addedAttachments: [eventAttachment, sampleAttachment],
              removedAttachments: [],
            },
          }],
          nextBeforeVersion: null,
        }
      }
      return sampleDetail
    })
    rawMock.mockImplementation(async path => path.includes('/preview')
      ? new Response('<html><body><h1>安全报告</h1></body></html>', { status: 200 })
      : new Response(new Uint8Array([137, 80, 78, 71]), { status: 200, headers: { 'Content-Type': 'image/png' } }))

    const root = mount(() => h(TaskDetailDialog, {
      taskKey: { projectId: 'p1', taskId: 't1' }, revision: 0, meId: 'u1',
    }))
    await flush()

    button(root, 'bench-report.png').click()
    await flush()
    expect(root.querySelector('.attachment-preview-dialog')).not.toBeNull()
    expect(Array.from(root.querySelectorAll('.scope-btn')).map(b => b.textContent?.trim()))
      .toEqual(['本组 (1)', '全部 (2)'])
    expect(root.querySelectorAll('[role="tab"]')).toHaveLength(1)
    root.querySelectorAll<HTMLButtonElement>('.scope-btn')[1]!.click()
    await flush()
    expect(root.querySelectorAll('[role="tab"]')).toHaveLength(2)
    expect(root.textContent).toContain('动态 v2')

    root.querySelector<HTMLButtonElement>('[aria-label="关闭预览"]')!.click()
    await flush()
    expect(root.querySelector('.attachment-preview-dialog')).toBeNull()

    button(root, 'explain-analyze.html').click()
    await flush()
    expect(root.querySelector('.attachment-preview-dialog')).not.toBeNull()
    expect(Array.from(root.querySelectorAll('.scope-btn')).map(b => b.textContent?.trim()))
      .toEqual(['本组 (1)', '全部 (2)'])
    expect(root.querySelector('iframe.sandbox-frame')).not.toBeNull()

    const changeButtons = Array.from(root.querySelectorAll<HTMLButtonElement>('.history-attachment-btn'))
    expect(changeButtons.map(button => button.textContent?.trim())).toEqual(['explain-analyze.html', 'bench-report.png'])
    const changeButton = changeButtons.find(button => button.textContent?.trim() === 'bench-report.png')!
    root.querySelector<HTMLButtonElement>('[aria-label="关闭预览"]')!.click()
    await flush()
    changeButton.click()
    await flush()
    expect(root.querySelector('.attachment-preview-dialog')).not.toBeNull()
    expect(root.querySelector<HTMLButtonElement>('[data-key="att-1"]')).not.toBeNull()
  })

  it('opens TaskFormDialog attachment preview and closes only the preview on Escape without losing the draft', async () => {
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:form-image')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    apiMock.mockImplementation(async path => {
      if (path.includes('assignees')) return { items: [{ id: 'u1', displayName: '林晨' }], nextCursor: null }
      if (path.includes('/tasks/tags')) return { items: [{ tag: '性能', count: 5 }], nextCursor: null }
      return { ...sampleDetail, status: 'in_progress', closedAt: null }
    })
    rawMock.mockImplementation(async () => new Response(new Uint8Array([137, 80, 78, 71]), {
      status: 200,
      headers: { 'Content-Type': 'image/png' },
    }))
    const openTask: Detail = { ...sampleDetail, status: 'in_progress', closedAt: null }
    const root = mount(() => h(TaskFormDialog, {
      mode: 'edit',
      task: openTask,
      scope: 'p1',
      meId: 'u1',
      projects: [{ id: 'p1', name: '核心后端' }],
    }))
    await flush()

    const titleInput = root.querySelector<HTMLInputElement>('input[autofocus]')!
    titleInput.value = '未保存的草稿标题'
    titleInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()

    button(root, 'bench-report.png').click()
    await flush()
    expect(root.querySelector('.attachment-preview-dialog')).not.toBeNull()

    const escape = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })
    window.dispatchEvent(escape)
    await flush()

    expect(root.querySelector('.attachment-preview-dialog')).toBeNull()
    expect(root.querySelector('form')).not.toBeNull()
    expect(root.querySelector<HTMLInputElement>('input[autofocus]')?.value).toBe('未保存的草稿标题')
  })

  it('uploads dropped files and file-only pasted images while leaving plain-text paste untouched', async () => {
    const staged = ref<AttachmentView[]>([])
    rawMock.mockImplementation(async () => new Response(JSON.stringify(sampleAttachment), {
      status: 201,
      headers: { 'Content-Type': 'application/json' },
    }))
    const section = ref<InstanceType<typeof TaskAttachmentsSection> | null>(null)
    const root = mount(() => h(TaskAttachmentsSection, {
      ref: section,
      projectId: 'p1',
      editable: true,
      staged: staged.value,
      'onUpdate:staged': (items: AttachmentView[]) => { staged.value = items },
    }))
    await flush()

    const file = new File(['png'], 'bench-report.png', { type: 'image/png' })
    const drop = new Event('drop', { bubbles: true, cancelable: true }) as DragEvent
    Object.defineProperty(drop, 'dataTransfer', { value: { files: [file], types: ['Files'] } })
    root.querySelector('.attachments-box')!.dispatchEvent(drop)
    await flush()
    expect(rawMock.mock.calls.some(([path]) => String(path).includes('/tasks/attachments?'))).toBe(true)
    expect(staged.value).toHaveLength(1)

    rawMock.mockClear()
    const pasted = new Event('paste', { cancelable: true }) as ClipboardEvent
    Object.defineProperty(pasted, 'clipboardData', {
      value: {
        items: [{ kind: 'file', getAsFile: () => new File(['shot'], '', { type: 'image/png' }) }],
        files: [],
      },
    })
    expect(section.value!.handlePaste(pasted)).toBe(true)
    expect(pasted.defaultPrevented).toBe(true)
    await flush()
    const pasteCall = rawMock.mock.calls.find(([path]) => String(path).includes('screenshot-'))
    expect(pasteCall).toBeTruthy()

    rawMock.mockClear()
    const textPaste = new Event('paste', { cancelable: true }) as ClipboardEvent
    Object.defineProperty(textPaste, 'clipboardData', {
      value: { items: [{ kind: 'string', getAsFile: () => null }], files: [] },
    })
    expect(section.value!.handlePaste(textPaste)).toBe(false)
    expect(textPaste.defaultPrevented).toBe(false)
    expect(rawMock).not.toHaveBeenCalled()
  })

  it('serializes overlapping attachment uploads and keeps every staged file', async () => {
    const staged = ref<AttachmentView[]>([])
    const resolvers: Array<() => void> = []
    let call = 0
    rawMock.mockImplementation(() => new Promise(resolve => {
      const index = ++call
      resolvers.push(() => resolve(new Response(JSON.stringify({
        ...sampleAttachment,
        attachmentId: `batch-${index}`,
        fileName: `batch-${index}.png`,
      }), { status: 201, headers: { 'Content-Type': 'application/json' } })))
    }))
    const section = ref<InstanceType<typeof TaskAttachmentsSection> | null>(null)
    mount(() => h(TaskAttachmentsSection, {
      ref: section,
      projectId: 'p1',
      editable: true,
      staged: staged.value,
      'onUpdate:staged': (items: AttachmentView[]) => { staged.value = items },
    }))
    await flush()

    const first = section.value!.uploadFiles([new File(['a'], 'a.png', { type: 'image/png' })])
    const second = section.value!.uploadFiles([new File(['b'], 'b.png', { type: 'image/png' })])
    await flush()
    expect(resolvers).toHaveLength(1)
    resolvers.shift()!()
    await flush()
    expect(resolvers).toHaveLength(1)
    resolvers.shift()!()
    await first
    await second
    expect(staged.value.map(item => item.attachmentId).sort()).toEqual(['batch-1', 'batch-2'])
  })

  it('self-deletes an upload that resolves after the attachment section unmounts', async () => {
    const staged = ref<AttachmentView[]>([])
    let release: (() => void) | undefined
    const deletes: string[] = []
    rawMock.mockImplementation(async (path, init) => {
      if (init?.method === 'DELETE') {
        deletes.push(String(path))
        return new Response(null, { status: 204 })
      }
      return new Promise(resolve => {
        release = () => resolve(new Response(JSON.stringify({ ...sampleAttachment, attachmentId: 'late-1' }), {
          status: 201, headers: { 'Content-Type': 'application/json' },
        }))
      })
    })
    mount(() => h(TaskAttachmentsSection, {
      projectId: 'p1',
      editable: true,
      staged: staged.value,
      'onUpdate:staged': (items: AttachmentView[]) => { staged.value = items },
    }))
    await flush()
    const fileInput = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', { value: [new File(['x'], 'late.png', { type: 'image/png' })] })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    apps.pop()!.unmount()
    await flush()
    release!()
    await flush()
    expect(staged.value).toHaveLength(0)
    expect(deletes.some(path => path.includes('late-1'))).toBe(true)
  })

  it('suppresses browser navigation for rejected file drops in task attachments and ignores plain-text drags', async () => {
    rawMock.mockImplementation(async () => new Response(JSON.stringify(sampleAttachment), {
      status: 201, headers: { 'Content-Type': 'application/json' },
    }))
    const full = mount(() => h(TaskAttachmentsSection, {
      projectId: 'p1', editable: true, maxCount: 0, staged: [],
    }))
    await flush()
    const file = new File(['png'], 'full.png', { type: 'image/png' })
    const rejected = new Event('drop', { bubbles: true, cancelable: true }) as DragEvent
    Object.defineProperty(rejected, 'dataTransfer', { value: { files: [file], types: ['Files'] } })
    full.querySelector('.attachments-box')!.dispatchEvent(rejected)
    await flush()
    expect(rejected.defaultPrevented).toBe(true)
    expect(full.querySelector('.att-drop-hint')).toBeNull()
    expect(full.textContent).toContain('附件数量不能超过 0 个。')
    expect(rawMock).not.toHaveBeenCalled()

    apps.pop()!.unmount()
    const disabled = mount(() => h(TaskAttachmentsSection, {
      projectId: 'p1', editable: true, disabled: true, maxCount: 20, staged: [],
    }))
    await flush()
    const denied = new Event('drop', { bubbles: true, cancelable: true }) as DragEvent
    Object.defineProperty(denied, 'dataTransfer', { value: { files: [file], types: ['Files'] } })
    disabled.querySelector('.attachments-box')!.dispatchEvent(denied)
    await flush()
    expect(denied.defaultPrevented).toBe(true)
    expect(disabled.textContent).toContain('当前附件区域不可编辑。')

    const textDrag = new Event('drop', { bubbles: true, cancelable: true }) as DragEvent
    Object.defineProperty(textDrag, 'dataTransfer', { value: { files: [], types: ['text/plain'] } })
    disabled.querySelector('.attachments-box')!.dispatchEvent(textDrag)
    expect(textDrag.defaultPrevented).toBe(false)
    expect(rawMock).not.toHaveBeenCalled()
  })

  it('never uploads files dropped into a read-only attachment section', async () => {
    rawMock.mockImplementation(async () => new Response(JSON.stringify(sampleAttachment), {
      status: 201, headers: { 'Content-Type': 'application/json' },
    }))
    const root = mount(() => h(TaskAttachmentsSection, {
      projectId: 'p1', editable: false, maxCount: 20, staged: [], existing: [],
    }))
    await flush()
    const drop = new Event('drop', { bubbles: true, cancelable: true }) as DragEvent
    Object.defineProperty(drop, 'dataTransfer', {
      value: { files: [new File(['png'], 'readonly.png', { type: 'image/png' })], types: ['Files'] },
    })
    root.querySelector('.attachments-box')!.dispatchEvent(drop)
    await flush()
    expect(drop.defaultPrevented).toBe(true)
    expect(root.querySelector('.att-drop-hint')).toBeNull()
    expect(root.textContent).toContain('当前附件区域为只读。')
    expect(rawMock).not.toHaveBeenCalled()
  })

  it('disables task submission while a staged attachment delete is in flight and retains it on failure', async () => {
    vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    apiMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path.includes('assignees')) return { items: [{ id: 'u1', displayName: '林晨' }], nextCursor: null }
      if (path.includes('/tasks/tags')) return { items: [], nextCursor: null }
      if (init?.method === 'PATCH') throw new Error('submit must be blocked')
      return sampleDetail
    })
    let deleteRelease: (() => void) | undefined
    let deleteCalls = 0
    rawMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (init?.method === 'POST') {
        const fileName = new URL(String(path), 'http://local').searchParams.get('fileName') ?? 'staged.png'
        return new Response(JSON.stringify({ ...sampleAttachment, attachmentId: `staged-${fileName}`, fileName }), {
          status: 201, headers: { 'Content-Type': 'application/json' },
        })
      }
      if (init?.method === 'DELETE') {
        deleteCalls += 1
        if (deleteCalls === 1) {
          return new Promise<Response>(resolve => {
            deleteRelease = () => resolve(new Response(null, { status: 204 }))
          })
        }
        return new Response(JSON.stringify({ error: 'boom' }), {
          status: 500, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(null, { status: 204 })
    })
    const openTask: Detail = { ...sampleDetail, status: 'in_progress', closedAt: null, attachments: [] }
    const root = mount(() => h(TaskFormDialog, {
      mode: 'edit', task: openTask, scope: 'p1', meId: 'u1',
      projects: [{ id: 'p1', name: '核心后端' }],
    }))
    await flush()
    const fileInput = root.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', {
      value: [new File(['png'], 'staged.png', { type: 'image/png' })], configurable: true,
    })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    button(root, '移除').click()
    await flush()
    const blockedSubmit = button(root, '附件上传中…')
    expect((blockedSubmit as HTMLButtonElement).disabled).toBe(true)
    root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(apiMock.mock.calls.some(([, init]) => init?.method === 'PATCH')).toBe(false)

    deleteRelease!()
    await flush()
    expect(root.textContent).not.toContain('staged.png')
    expect((button(root, '保存') as HTMLButtonElement).disabled).toBe(false)

    Object.defineProperty(fileInput, 'files', {
      value: [new File(['png'], 'staged-fail.png', { type: 'image/png' })], configurable: true,
    })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    button(root, '移除').click()
    await flush()
    expect(root.textContent).toContain('staged-fail.png')
    expect(root.querySelector('[role="alert"]')).not.toBeNull()
  })

  it('accepts 0.1-decimal story points via step="any", keeps create submit enabled with projects, and jumps to projectId from another tab', async () => {
    const root = mount(() => h(TaskFormDialog, {
      mode: 'create',
      scope: 'all',
      meId: 'u1',
      projects: [{ id: 'p1', name: '核心后端' }, { id: 'p2', name: '前端体验' }],
    }))
    await flush()
    const pts = root.querySelector<HTMLInputElement>('input[data-field="estimatedPoints"]')!
    expect(pts.getAttribute('step')).toBe('any')
    pts.value = '1.2'
    pts.dispatchEvent(new Event('input', { bubbles: true }))
    expect(pts.validity.valid).toBe(true)
    const submitBtn = button(root, '创建任务') as HTMLButtonElement
    expect(submitBtn.disabled).toBe(false)
    const tabs = [...root.querySelectorAll<HTMLButtonElement>('[role="tab"]')]
    tabs[1].click()
    await flush()
    expect(tabs[1].getAttribute('aria-selected')).toBe('true')
    root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(tabs[0].getAttribute('aria-selected')).toBe('true')
  })
})
