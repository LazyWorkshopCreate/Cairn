import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  DEFAULT_TASK_COLUMNS,
  formatPoints,
  formatWorkloadSummary,
  normalizeTaskListPreferences,
  parsePointsText,
  type Detail,
} from './tasksApi'

const apiMock = vi.fn()
vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: (...args: unknown[]) => apiMock(...args),
}))

vi.mock('vue-router', () => ({
  useRouter: () => ({ push: vi.fn() }),
}))

vi.mock('./TaskRichEditor.vue', async () => {
  const { defineComponent, h } = await import('vue')
  return {
    default: defineComponent({
      name: 'TaskRichEditor',
      props: { modelValue: { type: String, default: '' } },
      emits: ['update:modelValue', 'update:format'],
      setup(props, { emit }) {
        return () =>
          h('textarea', {
            class: 'mock-rich-editor',
            value: props.modelValue,
            onInput: (e: Event) => emit('update:modelValue', (e.target as HTMLTextAreaElement).value),
          })
      },
    }),
  }
})

vi.mock('element-plus', async () => {
  const { defineComponent, h } = await import('vue')
  return {
    ElDialog: defineComponent({
      name: 'ElDialog',
      props: { modelValue: Boolean, title: String },
      setup(props, { slots }) {
        return () =>
          props.modelValue
            ? h('div', { class: 'el-dialog-stub' }, [slots.default?.(), slots.footer?.()])
            : null
      },
    }),
  }
})

import { ApiError } from '../api'
import TaskDetailDialog from './TaskDetailDialog.vue'
import TaskFormDialog from './TaskFormDialog.vue'

let activeApps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const host = document.createElement('div')
  document.body.appendChild(host)
  const app = createApp(defineComponent({ render }))
  app.mount(host)
  activeApps.push(app)
  return host
}

async function flush() {
  for (let i = 0; i < 4; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

function setInput(el: HTMLInputElement | HTMLTextAreaElement, value: string) {
  el.value = value
  el.dispatchEvent(new Event('input', { bubbles: true }))
  el.dispatchEvent(new Event('change', { bubbles: true }))
}

describe('Task Story Points UI & helpers', () => {
  beforeEach(() => {
    apiMock.mockReset()
  })

  afterEach(() => {
    for (const app of activeApps) app.unmount()
    activeApps = []
    document.body.innerHTML = ''
  })

  it.each(['native permalink', 'attachmentIds', 'lineEnd'])('routes %s errors to Resources with the draft intact', async (failure) => {
    apiMock.mockImplementation(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'POST') throw new ApiError(422, 'Invalid resource', 'invalid', failure)
      return { items: [] }
    })
    const host = mount(() => h(TaskFormDialog, { mode: 'create', scope: 'p', meId: 'u',
      projects: [{ id: 'p', name: 'Project' }] }))
    const click = (label: string) => [...host.querySelectorAll('button')]
      .find(button => button.textContent?.trim() === label)!.click()
    const title = host.querySelector<HTMLInputElement>('input[placeholder="输入清晰具体的任务标题"]')!
    await flush()
    setInput(title, 'Draft title')
    click('附件与关联')
    await flush()
    let focused: HTMLElement
    if (failure === 'attachmentIds') {
      focused = host.querySelector<HTMLElement>('[data-field=attachments] button')!
    } else {
      click('+ Git')
      await flush()
      const field = (name: string) => host.querySelector<HTMLInputElement>(`.git-fields input[name=${name}]`)!
      if (failure === 'native permalink') {
        focused = field('permalink')
        setInput(focused as HTMLInputElement, 'not a URL')
        // happy-dom does not implement Chromium's URL input validation.
        Object.defineProperty(focused, 'validity', { get: () => ({ valid: false }) })
        host.querySelector<HTMLButtonElement>('.refs-box .collapse-toggle')!.click()
      } else {
        setInput(field('repositoryUrl'), 'https://git.example.test/owner/repo')
        setInput(field('commit'), 'a'.repeat(40))
        setInput(field('path'), 'src/main.cs')
        await flush()
        setInput(field('linestart'), '20')
        await flush()
        setInput(field('lineend'), '10')
        click('添加代码关联')
        await flush()
        focused = host.querySelector<HTMLElement>('[data-pending-reference="0"]')!
      }
    }
    click('基本信息')
    await flush()
    host.querySelector('#task-form-main')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(host.querySelector('[role=tab][aria-selected=true]')?.textContent?.trim()).toBe('附件与关联')
    expect(document.activeElement).toBe(focused)
    expect(title.value).toBe('Draft title')
    if (failure === 'native permalink')
      expect(apiMock.mock.calls.filter(([, init]) => init?.method === 'POST')).toHaveLength(0)
  })

  it('formats and validates story points and keeps workload in default columns', () => {
    expect(DEFAULT_TASK_COLUMNS.some(c => c.key === 'workload' && c.visible)).toBe(true)
    const prefs = normalizeTaskListPreferences({ columns: [{ key: 'status', visible: false, locked: false }], pageSize: 20 })
    expect(prefs.columns.some(c => c.key === 'workload' && c.visible)).toBe(true)

    expect(formatPoints(null)).toBe('—')
    expect(formatPoints(2.0)).toBe('2')
    expect(formatPoints(2.5)).toBe('2.5')
    expect(formatWorkloadSummary(5, 2.5)).toBe('2.5 / 5 点')
    expect(formatWorkloadSummary(null, 3)).toBe('3 点')
    expect(formatWorkloadSummary(null, 0)).toBe('—')

    expect(parsePointsText('5.5', { allowNegative: false, allowZero: true, fieldLabel: '预估点数' })).toEqual({ value: 5.5 })
    expect(parsePointsText('-1', { allowNegative: false, allowZero: true, fieldLabel: '预估点数' }).error).toContain('不能为负数')
    expect(parsePointsText('0', { allowNegative: true, allowZero: false, fieldLabel: '消耗点数' }).error).toContain('不能为 0')
    expect(parsePointsText('1.25', { allowNegative: true, allowZero: false, fieldLabel: '消耗点数' }).error).toContain('1 位小数')
    expect(parsePointsText('-1.5', { allowNegative: true, allowZero: false, fieldLabel: '消耗点数' })).toEqual({ value: -1.5 })
  })

  it('submits estimatedPoints on create and negative reversal pointsDelta on progress while blocking underflow', async () => {
    const projectId = '11111111-1111-1111-1111-111111111111'
    const taskId = '22222222-2222-2222-2222-222222222222'
    const meId = '33333333-3333-3333-3333-333333333333'

    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/assignees')) return { items: [{ id: meId, displayName: 'Alice' }], nextCursor: null }
      if (path.includes('/tags')) return { items: [] }
      return { projectId, taskId }
    })

    const createHost = mount(() =>
      h(TaskFormDialog, {
        mode: 'create',
        scope: projectId,
        meId,
        projects: [{ id: projectId, name: 'Demo' }],
      }),
    )
    await flush()

    setInput(createHost.querySelector<HTMLInputElement>('input[placeholder*="任务标题"]')!, 'Build Story Points')
    setInput(createHost.querySelector<HTMLInputElement>('input[name="dueDate"]')!, '2026-11-30')
    const chip5 = Array.from(createHost.querySelectorAll<HTMLButtonElement>('button.pt-chip')).find(
      b => b.textContent?.trim() === '5',
    )!
    chip5.click()
    await flush()
    createHost.querySelector<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()

    const postCall = apiMock.mock.calls.find(c => c[1]?.method === 'POST')
    expect(postCall).toBeTruthy()
    const postBody = JSON.parse(String(postCall![1].body))
    expect(postBody.estimatedPoints).toBe(5)

    // Progress mode: block negative reversal exceeding current spentPoints (2), then accept -1.5
    apiMock.mockClear()
    const existingTask: Detail = {
      projectId,
      projectName: 'Demo',
      taskId,
      title: 'Build Story Points',
      assigneeId: meId,
      assigneeDisplayName: 'Alice',
      status: 'in_progress',
      plannedStartDate: null,
      dueDate: '2026-11-30',
      latestProgress: null,
      version: 2,
      etag: '"task-22222222-2222-2222-2222-222222222222-2"',
      isOverdue: false,
      needsReassignment: false,
      updatedAt: '2026-11-19T10:00:00Z',
      webUrl: `/tasks/${projectId}/${taskId}`,
      description: '',
      createdAt: '2026-11-19T09:00:00Z',
      createdBy: meId,
      closedAt: null,
      closedBy: null,
      closedChannel: null,
      cancelReason: null,
      canWrite: true,
      references: [],
      estimatedPoints: 5,
      spentPoints: 2,
      remainingPoints: 3,
    }

    const progressHost = mount(() =>
      h(TaskFormDialog, {
        mode: 'progress',
        task: existingTask,
        scope: projectId,
        meId,
        projects: [{ id: projectId, name: 'Demo' }],
      }),
    )
    await flush()

    const textarea = progressHost.querySelector<HTMLTextAreaElement>('textarea')
    if (textarea) {
      setInput(textarea, '冲正此前多填的点数')
    } else {
      // CodeMirror contenteditable fallback in SourceEditor
      const cmContent = progressHost.querySelector<HTMLElement>('.cm-content')
      expect(cmContent).toBeTruthy()
      cmContent!.textContent = '冲正此前多填的点数'
      cmContent!.dispatchEvent(new InputEvent('input', { bubbles: true }))
    }
    const deltaInput = progressHost.querySelector<HTMLInputElement>('input[placeholder*="例如 2 或 -1"]')!
    setInput(deltaInput, '-3')
    await flush()
    progressHost.querySelector<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(progressHost.textContent).toContain('冲正点数不能超过当前已消耗点数')
    expect(apiMock.mock.calls.some(c => c[1]?.method === 'PATCH')).toBe(false)

    setInput(deltaInput, '-1.5')
    await flush()
    progressHost.querySelector<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    const patchCall = apiMock.mock.calls.find(c => c[1]?.method === 'PATCH')
    expect(patchCall).toBeTruthy()
    const patchBody = JSON.parse(String(patchCall![1].body))
    expect(patchBody.kind).toBe('progress')
    expect(patchBody.pointsDelta).toBe(-1.5)
  })

  it('renders workload summary bar and immutable spend/reversal timeline pills in TaskDetailDialog', async () => {
    const projectId = '11111111-1111-1111-1111-111111111111'
    const taskId = '22222222-2222-2222-2222-222222222222'
    const meId = '33333333-3333-3333-3333-333333333333'

    apiMock.mockImplementation(async (path: string) => {
      if (path.endsWith('/events')) {
        return {
          items: [
            {
              version: 3,
              kind: 'progress',
              actorId: meId,
              actorDisplayName: 'Alice',
              channel: 'web',
              at: '2026-11-19T11:00:00Z',
              note: '冲正误录',
              pointsDelta: -1,
              changes: { fields: { spentPoints: { from: 7, to: 6 } }, addedReferences: [], removedReferences: [] },
            },
            {
              version: 2,
              kind: 'progress',
              actorId: meId,
              actorDisplayName: 'Alice',
              channel: 'web',
              at: '2026-11-19T10:30:00Z',
              note: '核心联调',
              pointsDelta: 7,
              changes: { fields: { spentPoints: { from: 0, to: 7 } }, addedReferences: [], removedReferences: [] },
            },
          ],
          nextBeforeVersion: null,
        }
      }
      return {
        projectId,
        projectName: 'Demo',
        taskId,
        title: 'Story Points Detail',
        assigneeId: meId,
        assigneeDisplayName: 'Alice',
        status: 'in_progress',
        plannedStartDate: null,
        dueDate: '2026-11-30',
        latestProgress: '冲正误录',
        version: 3,
        etag: '"task-22222222-2222-2222-2222-222222222222-3"',
        isOverdue: false,
        needsReassignment: false,
        updatedAt: '2026-11-19T11:00:00Z',
        webUrl: `/tasks/${projectId}/${taskId}`,
        description: '',
        createdAt: '2026-11-19T09:00:00Z',
        createdBy: meId,
        closedAt: null,
        closedBy: null,
        closedChannel: null,
        cancelReason: null,
        canWrite: true,
        references: [],
        estimatedPoints: 5,
        spentPoints: 6,
        remainingPoints: 0,
      }
    })

    const host = mount(() =>
      h(TaskDetailDialog, {
        taskKey: { projectId, taskId },
        revision: 1,
        meId,
      }),
    )
    await flush()

    const text = host.textContent ?? ''
    expect(text).toContain('已消耗 6 点')
    expect(text).toContain('预估 5 点')
    expect(text).toContain('超出 1 点')
    expect(text).toContain('+7 点')
    expect(text).toContain('-1 点（冲正）')
  })
})
