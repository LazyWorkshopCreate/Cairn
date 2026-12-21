import { createApp, h, nextTick } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'

const { apiMock, rawMock } = vi.hoisted(() => ({ apiMock: vi.fn(), rawMock: vi.fn() }))

vi.mock('../api', () => ({
  api: apiMock,
  raw: rawMock,
  ApiError: class ApiError extends Error {
    status: number
    error?: string
    field?: string
    constructor(status: number, message: string, error?: string, field?: string) {
      super(message)
      this.status = status
      this.error = error
      this.field = field
    }
  },
  onSessionExpired: () => () => {},
}))

vi.mock('./TaskRichEditor.vue', () => ({
  default: {
    name: 'TaskRichEditor',
    props: ['modelValue', 'format'],
    emits: ['update:modelValue', 'update:format'],
    template: '<textarea :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />',
  },
}))

vi.mock('./TaskRichPreview.vue', () => ({
  default: {
    name: 'TaskRichPreview',
    props: ['content'],
    template: '<div class="rich-preview">{{ content }}</div>',
  },
}))

import RequirementPanel from './RequirementPanel.vue'
import RequirementFormDialog from './RequirementFormDialog.vue'
import { ApiError } from '../api'
import type { RequirementDetail } from './requirementsApi'
import ReleaseLedgerView from './ReleaseLedgerView.vue'
import TaskListView from './TaskListView.vue'

const PROJECT_ID = '11111111-1111-1111-1111-111111111111'
const REQ_ID = '22222222-2222-2222-2222-222222222222'
const USER_ID = '33333333-3333-3333-3333-333333333333'

async function flush() {
  await Promise.resolve()
  await nextTick()
  await new Promise(resolve => setTimeout(resolve, 0))
  await nextTick()
}

describe('Requirements Web UI (v0.5.0 S2)', () => {
  const cleanups: (() => void)[] = []

  afterEach(() => {
    for (const fn of cleanups.splice(0)) fn()
    document.body.replaceChildren()
    apiMock.mockReset()
  })





  it('renders requirements list with child task progress and Story Points rollup', async () => {
    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/tasks?')) {
        return { items: [
          { projectId: PROJECT_ID, taskId: 'child-task', requirementId: REQ_ID, title: '对应子任务', status: 'done', estimatedPoints: 2 },
          { projectId: PROJECT_ID, taskId: 'standalone', title: '不相关任务', status: 'todo' },
        ] }
      }
      if (path.includes('/requirements')) {
        return {
          items: [
            {
              requirementId: REQ_ID,
              projectId: PROJECT_ID,
              projectName: '知识库',
              title: '需求父级与归档治理',
              status: 'active',
              priority: 'high',
              ownerId: USER_ID,
              ownerDisplayName: '张三',
              owners: [{ id: USER_ID, displayName: '张三' }, { id: 'owner-2', displayName: '李四' }],
              targetDate: '2026-12-01',
              tags: ['v0.5.0'],
              createdAt: '2026-11-19T00:00:00Z',
              updatedAt: '2026-11-19T00:00:00Z',
              closedAt: null,
              version: 1,
              etag: `"req-${REQ_ID}-1"`,
              webUrl: `/tasks/${PROJECT_ID}/requirements/${REQ_ID}`,
              taskCount: 4,
              openTaskCount: 1,
              doneTaskCount: 3,
              canceledTaskCount: 0,
              overdueTaskCount: 0,
              estimatedPoints: 16,
              spentPoints: 12.5,
              remainingPoints: 3.5,
              completionPercent: 75,
            },
          ],
          totalCount: 1,
          page: 1,
          pageSize: 20,
          ungroupedTaskCount: 0,
          canCreateRequirement: true,
        }
      }
      throw new Error(`Unexpected API call: ${path}`)
    })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const opened: [string, string][] = []
    const openTask = vi.fn()
    const app = createApp({
      render: () =>
        h(RequirementPanel, {
          scope: PROJECT_ID,
          meId: USER_ID,
          writableProjects: [{ id: PROJECT_ID, name: '知识库' }],
          onOpenTask: openTask,
          onOpenRequirement: (p: string, r: string) => opened.push([p, r]),
        }),
    })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })

    await flush()

    expect(host.textContent).toContain('需求父级与归档治理')
    expect(host.textContent).toContain('进行中')
    expect(host.textContent).toContain('高')
    expect(host.textContent).toContain('3 / 4（75%）')
    expect(host.textContent).toContain('12.5 / 16 点')
    expect(host.textContent).toContain('新建需求')
    expect(host.querySelector('.toolbar-left .create-btn')?.textContent?.trim()).toBe('新建需求')
    expect(host.querySelector('.toolbar-right .toolbar-search input')).not.toBeNull()
    expect(host.querySelector('.avatar-dot')?.textContent?.trim()).toBe('张')
    expect([...host.querySelectorAll('.assignee-name')].map(element => element.textContent?.trim())).toEqual(['张三', '李四'])
    expect(host.querySelector('.status-pill .status-dot')).not.toBeNull()
    expect(host.querySelector('.title-line .tag-pill')?.textContent?.trim()).toBe('# v0.5.0')
    expect(host.querySelector('footer[aria-label="需求列表分页"]')).not.toBeNull()

    expect(host.querySelector('.child-link')?.textContent).toContain('对应子任务')
    expect(host.textContent).not.toContain('不相关任务')
    expect(host.textContent).toContain('查看全部 4 项子任务')
    host.querySelector<HTMLButtonElement>('.child-link')!.click()
    expect(openTask).toHaveBeenCalledWith(PROJECT_ID, 'child-task')

    // Toggle includeDescendants pill
    const descBtn = Array.from(host.querySelectorAll('button')).find(b => b.textContent?.trim() === '含子项目')!
    expect(descBtn.getAttribute('aria-pressed')).toBe('true')
    descBtn.click()
    await flush()
    expect(apiMock.mock.calls.at(-1)?.[0]).toContain('includeDescendants=false')

    const titleBtn = host.querySelector<HTMLButtonElement>('.req-title-btn')!
    titleBtn.click()
    await nextTick()
    expect(opened).toEqual([[PROJECT_ID, REQ_ID]])
  })

  it('shows clickable parent requirement chip on task list rows', async () => {
    const host = document.createElement('div')
    document.body.appendChild(host)
    const openedReqs: [string, string][] = []
    const app = createApp({
      render: () =>
        h(TaskListView, {
          rows: [
            {
              projectId: PROJECT_ID,
              projectName: '知识库',
              taskId: '44444444-4444-4444-4444-444444444444',
              requirementId: REQ_ID,
              requirementTitle: '需求父级与归档治理',
              title: '实现后端模型',
              assigneeId: USER_ID,
              assigneeDisplayName: '张三',
              status: 'in_progress',
              plannedStartDate: '2026-11-19',
              dueDate: '2026-11-28',
              latestProgress: null,
              version: 1,
              etag: '"task-44444444-4444-4444-4444-444444444444-1"',
              isOverdue: false,
              needsReassignment: false,
              updatedAt: '2026-11-19T00:00:00Z',
              webUrl: `/tasks/${PROJECT_ID}/44444444-4444-4444-4444-444444444444`,
              estimatedPoints: 5,
              spentPoints: 2,
            },
          ],
          onOpenRequirement: (p: string, r: string) => openedReqs.push([p, r]),
        }),
    })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })

    await nextTick()
    const chip = host.querySelector<HTMLButtonElement>('.req-chip')!
    expect(chip).not.toBeNull()
    expect(chip.textContent).toContain('需求：需求父级与归档治理')
    chip.click()
    expect(openedReqs).toEqual([[PROJECT_ID, REQ_ID]])
  })

  it('S05: hides RequirementDetailDialog without emitting close when editing or splitting child tasks, and hides ReleaseDetailDialog when recording results', async () => {
    const reqDetail = {
      requirementId: REQ_ID,
      projectId: PROJECT_ID,
      projectName: '知识库',
      title: '单层弹窗需求',
      description: '详情内容',
      descriptionFormat: 'markdown',
      status: 'active',
      priority: 'high',
      ownerId: USER_ID,
      ownerDisplayName: '张三',
      targetDate: null,
      tags: [],
      createdAt: '2026-11-26T00:00:00Z',
      updatedAt: '2026-11-26T00:00:00Z',
      closedAt: null,
      version: 1,
      etag: `"req-${REQ_ID}-1"`,
      webUrl: `/tasks/${PROJECT_ID}/requirements/${REQ_ID}`,
      canWrite: true,
      taskCount: 0,
      openTaskCount: 0,
      doneTaskCount: 0,
      canceledTaskCount: 0,
      overdueTaskCount: 0,
      estimatedPoints: 0,
      spentPoints: 0,
      remainingPoints: 0,
      completionPercent: 0,
      documentReferences: [],
      tasks: [],
    }
    const releaseDetail = {
      projectId: PROJECT_ID,
      projectName: '知识库',
      releaseId: 'rel-1',
      component: 'web',
      version: 'v1.0.0',
      siteRestricted: false,
      registeredAt: '2026-11-26T00:00:00Z',
      registeredBy: USER_ID,
      registeredByDisplayName: '张三',
      channel: 'web',
      webUrl: `/tasks/${PROJECT_ID}/releases/rel-1`,
      latestResults: [],
      linkedTasks: [],
      totalLinkedTasks: 0,
      nextTaskCursor: null,
    }

    apiMock.mockImplementation(async (path: string) => {
      if (path.endsWith(`/requirements/${REQ_ID}`)) return reqDetail
      if (path.includes('/requirements')) return { items: [], totalCount: 0, page: 1, pageSize: 20, ungroupedTaskCount: 0, canCreateRequirement: true }
      if (path.includes('/software-releases/rel-1/results')) return { items: [], nextCursor: null }
      if (path.includes('/software-releases/rel-1')) return releaseDetail
      if (path.includes('/software-releases')) return { items: [releaseDetail], nextCursor: null }
      if (path.includes('/ci-tests') || path.includes('/ci-deliveries')) return { items: [], runs: 0, hasMore: false }
      return { items: [], nextCursor: null }
    })

    const visibleDialogs = () =>
      Array.from(document.body.querySelectorAll<HTMLElement>('.el-dialog')).filter(el => {
        const ov = el.closest<HTMLElement>('.el-overlay')
        return !ov || (ov.style.display !== 'none' && !ov.classList.contains('dialog-fade-leave-active'))
      })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const onCloseReq = vi.fn()
    const app = createApp({
      render: () =>
        h(RequirementPanel, {
          scope: PROJECT_ID,
          meId: USER_ID,
          writableProjects: [{ id: PROJECT_ID, name: '知识库' }],
          detail: { projectId: PROJECT_ID, requirementId: REQ_ID },
          onCloseRequirement: onCloseReq,
        }),
    })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })
    await flush()

    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.classList.contains('app-scroll-dialog')).toBe(true)

    // Open edit -> RequirementDetailDialog hides cleanly without emitting close; RequirementFormDialog is the single visible dialog
    const editBtn = Array.from(document.body.querySelectorAll('button')).find(b => b.textContent?.trim() === '编辑')!
    editBtn.click()
    await flush()
    expect(onCloseReq).not.toHaveBeenCalled()
    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.classList.contains('managed-tabbed-dialog')).toBe(true)
    expect(visibleDialogs()[0]!.textContent).toContain('编辑需求')

    // Cancel edit -> RequirementDetailDialog restores cleanly
    const cancelBtn = Array.from(document.body.querySelectorAll('button')).find(b => b.textContent?.trim() === '取消')!
    cancelBtn.click()
    await flush()
    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.textContent).toContain('单层弹窗需求')

    // Open child task creation -> only 1 visible dialog
    const splitBtn = Array.from(document.body.querySelectorAll('button')).find(b => b.textContent?.trim() === '+ 拆分子任务')!
    splitBtn.click()
    await flush()
    expect(onCloseReq).not.toHaveBeenCalled()
    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.textContent).toContain('新建任务')

    app.unmount()
    host.remove()
    document.body.replaceChildren()

    // Verify ReleaseDetailDialog hides cleanly when opening ReleaseFormDialog
    const hostRel = document.createElement('div')
    document.body.appendChild(hostRel)
    const onCloseRel = vi.fn()
    const appRel = createApp({
      render: () =>
        h(ReleaseLedgerView, {
          scope: PROJECT_ID,
          writableProjects: [{ id: PROJECT_ID, name: '知识库' }],
          detail: { projectId: PROJECT_ID, releaseId: 'rel-1' },
          onCloseRelease: onCloseRel,
        }),
    })
    appRel.mount(hostRel)
    cleanups.push(() => {
      appRel.unmount()
      hostRel.remove()
    })
    await flush()

    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.classList.contains('app-scroll-dialog')).toBe(true)
    const recordBtn = Array.from(document.body.querySelectorAll('button')).find(b => b.textContent?.trim() === '登记发布结果')!
    recordBtn.click()
    await flush()
    expect(onCloseRel).not.toHaveBeenCalled()
    expect(visibleDialogs()).toHaveLength(1)
    expect(visibleDialogs()[0]!.classList.contains('app-scroll-dialog')).toBe(true)
    expect(visibleDialogs()[0]!.textContent).toContain('登记发布结果')
  })

  it('binds staged requirement attachments, reconciles attachment conflicts, previews, and reports the attachment tab', async () => {
    const existing = attachment('att-existing', 'existing.png')
    const remote = attachment('att-remote', 'remote.png')
    const staged = attachment('att-staged', 'staged.png')
    const detail = requirementDetail({ attachments: [existing] })
    const latest = requirementDetail({ attachments: [existing, remote], etag: '"req-2"', version: 2 })
    let patches = 0
    const patchBodies: Array<Record<string, unknown>> = []
    apiMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (path.includes('/assignees')) return { items: [], nextCursor: null }
      if (path.includes('/tags')) return { items: [], nextCursor: null }
      if (options?.method === 'PATCH') {
        patches += 1
        patchBodies.push(JSON.parse(String(options.body)) as Record<string, unknown>)
        if (patches === 1) throw new ApiError(412, 'version_conflict', 'version_conflict', 'ifMatch')
        return { projectId: PROJECT_ID, requirementId: REQ_ID }
      }
      if (path.endsWith(REQ_ID)) return latest
      throw new Error(`Unexpected API call: ${path}`)
    })
    rawMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (options?.method === 'POST') {
        return new Response(JSON.stringify(staged), { status: 201, headers: { 'Content-Type': 'application/json' } })
      }
      if (options?.method === 'DELETE') return new Response(null, { status: 204 })
      if (String(path).includes('/content')) {
        return new Response(new Uint8Array([137, 80, 78, 71]), { status: 200, headers: { 'Content-Type': 'image/png' } })
      }
      return new Response(null, { status: 204 })
    })
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:req-staged')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementFormDialog, {
        mode: 'edit', scope: PROJECT_ID, meId: USER_ID,
        projects: [{ id: PROJECT_ID, name: '知识库' }], requirement: detail,
      }),
    })
    app.mount(host)
    cleanups.push(() => { app.unmount(); host.remove() })
    await flush()

    const tab = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
      .find(button => button.textContent?.trim() === '需求说明')!
    tab.click()
    await flush()

    const fileInput = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', {
      value: [new File(['png'], 'staged.png', { type: 'image/png' })], configurable: true,
    })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(document.body.textContent).toContain('staged.png')

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === 'staged.png')!.click()
    await flush()
    expect(document.body.querySelector('[role="tablist"]')).not.toBeNull()
    expect(document.body.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:req-staged')
    document.body.querySelector<HTMLButtonElement>('[aria-label="关闭预览"]')!.click()
    await flush()

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '移除')!.click()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '保存修改')!.click()
    await flush()
    expect(document.body.textContent).toContain('附件')
    expect(document.body.querySelector('.requirement-conflicts')?.textContent).toContain('附件')

    const attachmentConflict = Array.from(document.body.querySelectorAll<HTMLFieldSetElement>('.requirement-conflicts fieldset'))
      .find(fieldset => fieldset.querySelector('legend')?.textContent?.trim() === '附件')!
    Array.from(attachmentConflict.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '使用草稿')!.click()
    await flush()
    expect(document.body.textContent).toContain('remote.png')
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '保存修改')!.click()
    await flush()

    expect(patches).toBe(2)
    expect(patchBodies[1]!.addAttachmentIds).toEqual([staged.attachmentId])
    expect(patchBodies[1]!.removeAttachmentIds).toEqual([existing.attachmentId])
  })

  it('discarding local attachments on a 412 keeps server files and deletes local staged uploads', async () => {
    const existing = attachment('att-existing', 'existing.png')
    const remote = attachment('att-remote', 'remote.png')
    const staged = attachment('att-staged', 'staged.png')
    const detail = requirementDetail({ attachments: [existing] })
    const latest = requirementDetail({ attachments: [existing, remote], etag: '"req-2"', version: 2 })
    let patches = 0
    const patchBodies: Array<Record<string, unknown>> = []
    const deletes: string[] = []
    apiMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (path.includes('/assignees')) return { items: [], nextCursor: null }
      if (path.includes('/tags')) return { items: [], nextCursor: null }
      if (options?.method === 'PATCH') {
        patches += 1
        patchBodies.push(JSON.parse(String(options.body)) as Record<string, unknown>)
        if (patches === 1) throw new ApiError(412, 'version_conflict', 'version_conflict', 'ifMatch')
        return { projectId: PROJECT_ID, requirementId: REQ_ID }
      }
      if (path.endsWith(REQ_ID)) return latest
      throw new Error(`Unexpected API call: ${path}`)
    })
    rawMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (options?.method === 'POST') {
        return new Response(JSON.stringify(staged), { status: 201, headers: { 'Content-Type': 'application/json' } })
      }
      if (options?.method === 'DELETE') {
        deletes.push(String(path))
        return new Response(null, { status: 204 })
      }
      return new Response(null, { status: 204 })
    })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementFormDialog, {
        mode: 'edit', scope: PROJECT_ID, meId: USER_ID,
        projects: [{ id: PROJECT_ID, name: '知识库' }], requirement: detail,
      }),
    })
    app.mount(host)
    cleanups.push(() => { app.unmount(); host.remove() })
    await flush()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
      .find(button => button.textContent?.trim() === '需求说明')!.click()
    await flush()
    const fileInput = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', {
      value: [new File(['png'], 'staged.png', { type: 'image/png' })], configurable: true,
    })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '移除')!.click()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '保存修改')!.click()
    await flush()

    const attachmentConflict = Array.from(document.body.querySelectorAll<HTMLFieldSetElement>('.requirement-conflicts fieldset'))
      .find(fieldset => fieldset.querySelector('legend')?.textContent?.trim() === '附件')!
    expect(attachmentConflict.textContent).toContain('remote.png')
    expect(document.body.querySelector<HTMLInputElement>('input[type="file"]')!.disabled).toBe(true)
    Array.from(attachmentConflict.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '使用服务端')!.click()
    await flush()
    expect(deletes.some(path => path.includes('att-staged'))).toBe(true)
    expect(document.body.textContent).toContain('remote.png')
    expect(document.body.querySelector('.requirement-conflicts')).toBeNull()
    expect(patches).toBe(1)
  })

  it('cleans up staged requirement attachments when the dialog is cancelled', async () => {
    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/assignees')) return { items: [], nextCursor: null }
      if (path.includes('/tags')) return { items: [], nextCursor: null }
      throw new Error(`Unexpected API call: ${path}`)
    })
    const staged = attachment('att-cancel', 'cancel.png')
    const deletes: string[] = []
    rawMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (options?.method === 'POST') {
        return new Response(JSON.stringify(staged), { status: 201, headers: { 'Content-Type': 'application/json' } })
      }
      if (options?.method === 'DELETE') {
        deletes.push(String(path))
        return new Response(null, { status: 204 })
      }
      return new Response(null, { status: 204 })
    })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementFormDialog, {
        mode: 'create', scope: PROJECT_ID, meId: USER_ID,
        projects: [{ id: PROJECT_ID, name: '知识库' }],
      }),
    })
    app.mount(host)
    cleanups.push(() => { app.unmount(); host.remove() })
    await flush()

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
      .find(button => button.textContent?.trim() === '需求说明')!.click()
    await flush()
    const fileInput = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', {
      value: [new File(['png'], 'cancel.png', { type: 'image/png' })], configurable: true,
    })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '取消')!.click()
    await flush()
    expect(deletes.some(path => path.includes('att-cancel'))).toBe(true)
  })
  it('clears and deletes staged requirement attachments when create-mode project changes', async () => {
    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/assignees')) return { items: [], nextCursor: null }
      if (path.includes('/tags')) return { items: [], nextCursor: null }
      throw new Error(`Unexpected API call: ${path}`)
    })
    const deletes: string[] = []
    rawMock.mockImplementation(async (path: string, options?: RequestInit) => {
      if (options?.method === 'POST') {
        return new Response(JSON.stringify({ ...attachment('switch-att', 'switch.png'), projectId: PROJECT_ID }), {
          status: 201, headers: { 'Content-Type': 'application/json' },
        })
      }
      if (options?.method === 'DELETE') {
        deletes.push(String(path))
        return new Response(null, { status: 204 })
      }
      return new Response(null, { status: 204 })
    })
    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementFormDialog, {
        mode: 'create', scope: 'all', meId: USER_ID,
        projects: [{ id: PROJECT_ID, name: '知识库' }, { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', name: '第二项目' }],
      }),
    })
    app.mount(host)
    cleanups.push(() => { app.unmount(); host.remove() })
    await flush()
    const projectSelect = document.body.querySelector<HTMLSelectElement>('select[data-field="projectId"]')!
    projectSelect.value = PROJECT_ID
    projectSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
      .find(button => button.textContent?.trim() === '需求说明')!.click()
    await flush()
    const fileInput = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(fileInput, 'files', { value: [new File(['png'], 'switch.png', { type: 'image/png' })] })
    fileInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(document.body.textContent).toContain('switch.png')

    Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]'))
      .find(button => button.textContent?.trim() === '基本信息')!.click()
    await flush()
    const select = document.body.querySelector<HTMLSelectElement>('select[data-field="projectId"]')!
    select.value = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(deletes.some(path => path.includes('switch-att'))).toBe(true)
    expect(document.body.textContent).not.toContain('switch.png')
  })

  it('clears requirement rows and emits permission-error on 403/404 list response', async () => {
    const denied = vi.fn()
    apiMock.mockRejectedValueOnce(new ApiError(403, 'Forbidden'))
    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementPanel, {
        scope: PROJECT_ID,
        meId: USER_ID,
        writableProjects: [{ id: PROJECT_ID, name: '知识库' }],
        onPermissionError: denied,
      }),
    })
    app.mount(host)
    cleanups.push(() => { app.unmount(); host.remove() })
    await flush()
    expect(denied).toHaveBeenCalledTimes(1)
    expect(host.querySelectorAll('.req-row')).toHaveLength(0)
  })

})


function attachment(attachmentId: string, fileName: string) {
  return {
    attachmentId, projectId: PROJECT_ID, fileName, contentType: 'image/png', sizeBytes: 1024,
    sha256: 'a'.repeat(64), previewable: true, previewKind: 'image',
    contentPath: `/v1/projects/${PROJECT_ID}/tasks/attachments/${attachmentId}/content`,
    previewPath: null, uploadedAt: '2026-11-21T06:00:00Z',
  }
}

function requirementDetail(overrides: Record<string, unknown> = {}) {
  return {
    requirementId: REQ_ID, projectId: PROJECT_ID, projectName: '知识库', title: '需求附件验收',
    description: '说明', descriptionFormat: 'markdown', status: 'active', priority: 'medium',
    ownerId: USER_ID, ownerDisplayName: '张三', targetDate: null, tags: [], createdAt: '2026-11-21T06:00:00Z',
    updatedAt: '2026-11-21T06:00:00Z', closedAt: null, version: 1, etag: `"req-${REQ_ID}-1"`,
    webUrl: `/tasks/${PROJECT_ID}/requirements/${REQ_ID}`, canWrite: true, createdBy: USER_ID, createdByDisplayName: '张三', closedBy: null, closedByDisplayName: null, taskCount: 0,
    openTaskCount: 0, doneTaskCount: 0, canceledTaskCount: 0, overdueTaskCount: 0,
    estimatedPoints: 0, spentPoints: 0, remainingPoints: 0, completionPercent: 0,
    documentReferences: [], attachments: [], tasks: [], ...overrides,
  } as RequirementDetail
}
