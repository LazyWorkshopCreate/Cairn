import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { layoutState } from '../mobile/layout'

const { apiMock, rawMock, confirmMock } = vi.hoisted(() => ({
  apiMock: vi.fn(),
  rawMock: vi.fn(),
  confirmMock: vi.fn(async () => true),
}))

vi.mock('../api', () => ({
  api: apiMock,
  raw: rawMock,
  ApiError: class ApiError extends Error {
    status: number
    constructor(status: number, message: string) {
      super(message)
      this.status = status
    }
  },
  onSessionExpired: () => () => {},
}))
vi.mock('../dialog', () => ({ confirmAction: confirmMock }))
vi.mock('./TaskRichPreview.vue', () => ({
  default: { props: ['content'], template: '<div class="rich-preview">{{ content }}</div>' },
}))
vi.mock('element-plus', async () => {
  const vue = await import('vue')
  return {
    ElDialog: vue.defineComponent({
      inheritAttrs: false,
      props: ['modelValue', 'title', 'fullscreen'],
      setup(props, { slots }) {
        return () => (props.modelValue ? vue.h('div', { role: 'dialog', 'aria-label': props.title }, slots.default?.()) : null)
      },
    }),
  }
})

import RequirementDetailDialog from './RequirementDetailDialog.vue'

const PROJECT_ID = '11111111-1111-1111-1111-111111111111'
const REQ_ID = '22222222-2222-2222-2222-222222222222'

function makeDetail(overrides: Record<string, unknown> = {}) {
  return {
    requirementId: REQ_ID,
    projectId: PROJECT_ID,
    projectName: '知识库',
    title: '生产工作台视觉巡检与响应式设计规范',
    description: '测试说明',
    descriptionFormat: 'markdown',
    status: 'active',
    priority: 'medium',
    ownerId: 'u-1',
    ownerDisplayName: '祁成隆',
    targetDate: '2026-11-30',
    tags: ['前端'],
    createdAt: '2026-11-21T06:00:00Z',
    updatedAt: '2026-11-21T06:00:00Z',
    closedAt: null,
    version: 1,
    etag: `"req-${REQ_ID}-1"`,
    webUrl: `/tasks/${PROJECT_ID}/requirements/${REQ_ID}`,
    canWrite: true,
    taskCount: 2,
    openTaskCount: 2,
    doneTaskCount: 0,
    canceledTaskCount: 0,
    overdueTaskCount: 1,
    estimatedPoints: 5,
    spentPoints: 2,
    remainingPoints: 3,
    completionPercent: 0,
    documentReferences: [],
    tasks: [
      {
        taskId: 't-1',
        projectId: PROJECT_ID,
        projectName: '知识库',
        title: 'S2｜窄屏需求详情使用卡片展示超长中文标题与ContinuousUnbrokenIdentifierStringVerificationTask',
        status: 'todo',
        statusName: '待办',
        statusCategory: 'todo',
        statusColor: 'gray',
        assigneeDisplayName: '祁成隆',
        estimatedPoints: 2,
        spentPoints: 0,
        dueDate: '2026-11-30',
        isOverdue: false,
      },
      {
        taskId: 't-2',
        projectId: PROJECT_ID,
        projectName: '知识库',
        title: '空字段与逾期测试子任务',
        status: 'in_progress',
        statusName: '进行中',
        statusCategory: 'in_progress',
        statusColor: 'blue',
        assigneeDisplayName: '',
        estimatedPoints: null,
        spentPoints: 0,
        dueDate: '2026-11-20',
        isOverdue: true,
      },
    ],
    ...overrides,
  }
}

async function flush() {
  for (let i = 0; i < 4; i++) {
    await Promise.resolve()
    await nextTick()
  }
  await new Promise(resolve => setTimeout(resolve, 0))
  await nextTick()
}

describe('RequirementDetailDialog responsive child tasks (S2)', () => {
  const apps: App[] = []
  const originalLevel = layoutState.level
  const OriginalResizeObserver = globalThis.ResizeObserver
  const resizeCallbacks: Array<() => void> = []

  beforeEach(() => {
    vi.clearAllMocks()
    resizeCallbacks.length = 0
    layoutState.level = 'wide'
    globalThis.ResizeObserver = class MockResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        resizeCallbacks.push(() => cb([], this as unknown as ResizeObserver))
      }
      observe() {}
      unobserve() {}
      disconnect() {}
    } as unknown as typeof ResizeObserver
  })

  afterEach(() => {
    while (apps.length) apps.pop()?.unmount()
    document.body.innerHTML = ''
    layoutState.level = originalLevel
    globalThis.ResizeObserver = OriginalResizeObserver
  })

  it('switches exclusively between table (wide) and cards (narrow/compact) via v-if and handles long names, empty fields, and navigation', async () => {
    apiMock.mockResolvedValue(makeDetail())
    const opened: Array<[string, string]> = []
    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementDetailDialog, {
        requirementKey: { projectId: PROJECT_ID, requirementId: REQ_ID },
        revision: 1,
        onOpenTask: (p: string, t: string) => opened.push([p, t]),
      }),
    })
    apps.push(app)
    app.mount(host)
    await flush()

    // Wide container renders table only
    expect(host.querySelector('table.child-table')).toBeTruthy()
    expect(host.querySelector('ul.child-card-list')).toBeNull()

    // Shrink container width below 680px (e.g. 820px medium dialog inner width ~640px)
    const detailRoot = host.querySelector('.req-detail') as HTMLElement
    let width = 640
    Object.defineProperty(detailRoot, 'clientWidth', { configurable: true, get: () => width })
    resizeCallbacks.forEach(cb => cb())
    await flush()

    expect(host.querySelector('table.child-table')).toBeNull()
    expect(host.querySelector('ul.child-card-list')).toBeTruthy()
    expect(host.querySelectorAll('.child-card').length).toBe(2)
    expect(host.querySelector('.child-card-meta')?.classList.contains('is-single-col')).toBe(false)

    // Further narrow (< 420px) falls back to single column meta
    width = 358
    resizeCallbacks.forEach(cb => cb())
    await flush()
    expect(host.querySelector('.child-card-meta')?.classList.contains('is-single-col')).toBe(true)

    // Verify full long title, empty assignee fallback, overdue class, and task jump
    const firstTitleBtn = host.querySelector('.child-card-title') as HTMLButtonElement
    expect(firstTitleBtn.textContent).toContain('ContinuousUnbrokenIdentifierStringVerificationTask')
    firstTitleBtn.click()
    expect(opened).toEqual([[PROJECT_ID, 't-1']])
    expect(host.textContent).toContain('未分配')
    expect(host.querySelector('.meta-date.overdue-text')?.textContent?.trim()).toBe('2026-11-20')
  })

  it('respects read-only permissions, empty child tasks, and attach picker on compact viewport', async () => {
    layoutState.level = 'compact'
    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/requirements/')) return makeDetail({ canWrite: false, tasks: [], taskCount: 0, openTaskCount: 0 })
      return { items: [] }
    })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementDetailDialog, {
        requirementKey: { projectId: PROJECT_ID, requirementId: REQ_ID },
        revision: 1,
      }),
    })
    apps.push(app)
    app.mount(host)
    await flush()

    expect(host.textContent).toContain('暂未拆分任务。')
    expect(host.querySelector('.child-actions')).toBeNull()
    expect(host.querySelector('.child-card-detach')).toBeNull()
  })

  it('copies the requirement link with manual fallback and badges child attachment counts in table and cards', async () => {
    const attachment = {
      attachmentId: 'att-1', projectId: PROJECT_ID, fileName: '需求图.png', contentType: 'image/png', sizeBytes: 2048,
      sha256: 'a'.repeat(64), previewable: true, previewKind: 'image',
      contentPath: `/v1/projects/${PROJECT_ID}/tasks/attachments/att-1/content`, previewPath: null,
      uploadedAt: '2026-11-21T06:00:00Z',
    }
    const detail = makeDetail({
      attachments: [attachment],
      tasks: [
        { ...makeDetail().tasks[0], attachmentCount: 2 },
        { ...makeDetail().tasks[1], attachmentCount: 0 },
      ],
    })
    apiMock.mockResolvedValue(detail)
    rawMock.mockResolvedValue(new Response(new Uint8Array([137, 80, 78, 71]), {
      status: 200, headers: { 'Content-Type': 'image/png' },
    }))
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:req-image')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const writeText = vi.fn(async () => { throw new Error('denied') })
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(RequirementDetailDialog, {
        requirementKey: { projectId: PROJECT_ID, requirementId: REQ_ID },
        revision: 1,
      }),
    })
    apps.push(app)
    app.mount(host)
    await flush()

    expect(host.querySelector('.attachment-count-badge')?.textContent?.trim()).toBe('2 附件')
    expect(host.querySelectorAll('.attachment-count-badge')).toHaveLength(1)

    // Read-only users can still copy the link; clipboard failure exposes a manual box.
    const copy = Array.from(host.querySelectorAll('button')).find(button => button.textContent?.trim() === '复制链接')!
    copy.click()
    await flush()
    expect(host.textContent).toContain('请选择并复制需求链接。')
    const manual = host.querySelector<HTMLInputElement>('input[aria-label="需求链接"]')
    expect(manual?.value).toBe(new URL(detail.webUrl, window.location.origin).href)

    // Native requirement attachment opens the shared preview modal.
    const name = Array.from(host.querySelectorAll('button')).find(button => button.textContent?.trim() === '需求图.png')!
    name.click()
    await flush()
    expect(host.querySelector('[role="tablist"]')).not.toBeNull()
    expect(host.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:req-image')

    // Compact layout uses cards and keeps the same badge.
    layoutState.level = 'compact'
    const cardHost = document.createElement('div')
    document.body.appendChild(cardHost)
    const cardApp = createApp({
      render: () => h(RequirementDetailDialog, {
        requirementKey: { projectId: PROJECT_ID, requirementId: REQ_ID },
        revision: 1,
      }),
    })
    apps.push(cardApp)
    cardApp.mount(cardHost)
    await flush()
    expect(cardHost.querySelector('table.child-table')).toBeNull()
    expect(cardHost.querySelector('.child-card .attachment-count-badge')?.textContent?.trim()).toBe('2 附件')
  })
})
