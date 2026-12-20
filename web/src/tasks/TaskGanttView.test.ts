import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../api'
import TaskGanttView from './TaskGanttView.vue'
import TaskPanel from './TaskPanel.vue'
import type { GanttAssigneeGroup, Row } from './tasksApi'

vi.mock('../api', async original => ({ ...await original<typeof import('../api')>(), api: vi.fn() }))
vi.mock('vue-router', async original => ({ ...await original<typeof import('vue-router')>(), useRouter: () => ({ push: vi.fn() }) }))
vi.mock('element-plus', async () => {
  const { defineComponent, h } = await import('vue')
  return {
    ElDialog: defineComponent({
      inheritAttrs: false,
      props: ['title', 'modelValue'],
      setup(props, { slots }) {
        return () => h('section', { role: 'dialog', 'aria-label': props.title }, [slots.default?.(), slots.footer?.()])
      },
    }),
  }
})

const mock = vi.mocked(api)
const apps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp(defineComponent({ setup: () => render }))
  app.mount(root)
  apps.push(app)
  return root
}

async function flush() {
  for (let i = 0; i < 4; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

function button(root: HTMLElement, text: string) {
  const found = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === text)
  if (!found) throw new Error('没有按钮 ' + text + ': ' + root.textContent)
  return found
}

const baseRow: Row = {
  projectId: 'p1',
  projectName: '核心后端',
  taskId: 't1',
  title: '超时保护改造',
  assigneeId: 'u1',
  assigneeDisplayName: '林晨',
  status: 'in_progress',
  plannedStartDate: '2026-11-10',
  dueDate: '2026-11-18',
  latestProgress: null,
  version: 1,
  etag: '"task-t1-1"',
  isOverdue: true,
  needsReassignment: false,
  updatedAt: '2026-11-18T02:00:00Z',
  webUrl: '/tasks/p1/t1',
}

const dateInfo = {
  businessDate: '2026-11-19',
  nextBusinessDayAt: '2026-11-19T16:00:00Z',
  canCreateTask: true,
}

beforeEach(() => {
  mock.mockReset()
})

afterEach(() => {
  for (const app of apps.splice(0)) app.unmount()
  document.body.replaceChildren()
})

describe('TaskGanttView (TV2-4)', () => {
  it('renders by-task bars, diamond milestone, today line, and cross-window markers', () => {
    const onOpen = vi.fn()
    const rows: Row[] = [
      baseRow,
      {
        ...baseRow,
        taskId: 't2',
        title: '跨窗长周期任务',
        plannedStartDate: '2026-10-25',
        dueDate: '2026-12-05',
        isOverdue: false,
      },
      {
        ...baseRow,
        taskId: 't3',
        title: '仅截止里程碑',
        plannedStartDate: null,
        dueDate: '2026-11-28',
        isOverdue: false,
        status: 'todo',
      },
    ]

    const root = mount(() =>
      h(TaskGanttView, {
        rows,
        groupBy: 'task',
        from: '2026-11-01',
        to: '2026-11-30',
        unit: 'month',
        total: 3,
        businessDate: '2026-11-19',
        onOpen,
      }),
    )

    expect(root.textContent).toContain('共 3 项')
    expect(root.querySelector('.today-pill')?.textContent?.trim()).toBe('今日 19')
    expect(root.querySelectorAll('.today-line').length).toBe(3)
    expect(root.querySelectorAll('.bar.point').length).toBe(1)
    expect(root.querySelectorAll('.left').length).toBe(1)
    expect(root.querySelectorAll('.right').length).toBe(1)
    expect(root.querySelector('.bar.bar-overdue')).not.toBeNull()

    const firstRow = root.querySelector<HTMLButtonElement>('.task-entry')!
    firstRow.click()
    expect(onOpen).toHaveBeenCalledWith(baseRow)
  })

  it('renders by-assignee groups, risk/overlap summaries, collapse/expand all & single, cross-window span clip, and itemsTruncated notice', async () => {
    const onOpen = vi.fn()
    const groups: GanttAssigneeGroup[] = [
      {
        assigneeId: 'u1',
        assigneeDisplayName: '林晨',
        taskCount: 205,
        overdueCount: 1,
        needsReassignmentCount: 0,
        spanStart: '2026-10-28',
        spanEnd: '2026-12-03',
        overlapDays: 3,
        itemsTruncated: true,
        items: [
          baseRow,
          {
            ...baseRow,
            taskId: 't2',
            title: '索引优化',
            plannedStartDate: '2026-11-16',
            dueDate: '2026-11-22',
            isOverdue: false,
          },
        ],
      },
      {
        assigneeId: 'u2',
        assigneeDisplayName: '陈思',
        taskCount: 1,
        overdueCount: 0,
        needsReassignmentCount: 1,
        spanStart: '2026-11-14',
        spanEnd: '2026-11-28',
        overlapDays: 0,
        itemsTruncated: false,
        items: [
          {
            ...baseRow,
            taskId: 't3',
            title: '权限核验',
            assigneeId: 'u2',
            assigneeDisplayName: '陈思',
            isOverdue: false,
            needsReassignment: true,
            plannedStartDate: null,
            dueDate: '2026-11-28',
          },
        ],
      },
    ]

    const root = mount(() =>
      h(TaskGanttView, {
        rows: [],
        groups,
        groupBy: 'assignee',
        from: '2026-11-01',
        to: '2026-11-30',
        unit: 'month',
        total: 206,
        assigneeCount: 2,
        businessDate: '2026-11-19',
        onOpen,
      }),
    )

    expect(root.textContent).toContain('2 人 · 206 项')
    expect(root.textContent).toContain('个人总占期')
    expect(root.textContent).toContain('仅截止日')
    expect(root.textContent).toContain('1 项逾期')
    expect(root.textContent).toContain('并行 3 天')
    expect(root.textContent).toContain('1 项需改派')
    expect(root.textContent).toContain('当前时间窗仅展示前 2 项（共 205 项任务）')
    // Cross-window clipping arrows on Lin Chen's personal span summary bar
    const summaryBars = root.querySelectorAll('.summary-bar')
    expect(summaryBars).toHaveLength(2)
    expect(summaryBars[0]!.querySelector('.left')).not.toBeNull()
    expect(summaryBars[0]!.querySelector('.right')).not.toBeNull()
    expect(root.querySelectorAll('.task-entry.is-child')).toHaveLength(3)

    // Click child task opens detail
    root.querySelector<HTMLButtonElement>('.task-entry.is-child')!.click()
    expect(onOpen).toHaveBeenCalledWith(baseRow)

    // Collapse single group (林晨)
    root.querySelectorAll<HTMLButtonElement>('.group-toggle')[0]!.click()
    await flush()
    expect(root.querySelectorAll('.task-entry.is-child')).toHaveLength(1)
    expect(root.querySelectorAll('.summary-bar.is-collapsed')).toHaveLength(1)

    // Collapse all -> toggle label changes to 全部展开
    button(root, '全部折叠').click()
    await flush()
    expect(root.querySelectorAll('.task-entry.is-child')).toHaveLength(0)
    expect(button(root, '全部展开')).toBeTruthy()

    // Expand all
    button(root, '全部展开').click()
    await flush()
    expect(root.querySelectorAll('.task-entry.is-child')).toHaveLength(3)
    expect(button(root, '全部折叠')).toBeTruthy()
  })

  it('renders empty state when zero items or zero groups', () => {
    const emptyTask = mount(() =>
      h(TaskGanttView, {
        rows: [],
        groupBy: 'task',
        from: '2026-11-01',
        to: '2026-11-30',
        unit: 'month',
        total: 0,
      }),
    )
    expect(emptyTask.textContent).toContain('当前筛选范围内没有任务。')

    const emptyAssignee = mount(() =>
      h(TaskGanttView, {
        rows: [],
        groups: [],
        groupBy: 'assignee',
        from: '2026-11-01',
        to: '2026-11-30',
        unit: 'month',
        total: 0,
        assigneeCount: 0,
      }),
    )
    expect(emptyAssignee.textContent).toContain('当前筛选范围内没有任务。')
  })

  it('switches between by-task and by-assignee inside TaskPanel while preserving window and paginating assignees', async () => {
    mock.mockImplementation(async path => {
      const url = new URL(path, 'http://test')
      if (url.pathname.endsWith('/preferences/tasks-list')) return { columns: [], pageSize: 20, updatedAt: null }
      if (url.pathname.endsWith('assignee-filter')) return { items: [], nextCursor: null }
      if (url.searchParams.get('presentation') === 'gantt') {
        const from = url.searchParams.get('from') || '2026-11-01'
        const to = url.searchParams.get('to') || '2026-11-30'
        if (url.searchParams.get('groupBy') === 'assignee') {
          if (url.searchParams.get('cursor') === 'next-person') {
            return {
              ...dateInfo,
              presentation: 'gantt',
              groupBy: 'assignee',
              from,
              to,
              totalCount: 2,
              assigneeCount: 2,
              nextCursor: null,
              groups: [
                {
                  assigneeId: 'u2',
                  assigneeDisplayName: '周明',
                  taskCount: 1,
                  overdueCount: 0,
                  needsReassignmentCount: 0,
                  spanStart: '2026-11-12',
                  spanEnd: '2026-11-20',
                  overlapDays: 0,
                  itemsTruncated: false,
                  items: [{ ...baseRow, taskId: 't2', title: '第二页负责人的任务', assigneeId: 'u2', assigneeDisplayName: '周明' }],
                },
              ],
            }
          }
          return {
            ...dateInfo,
            presentation: 'gantt',
            groupBy: 'assignee',
            from,
            to,
            totalCount: 2,
            assigneeCount: 2,
            nextCursor: 'next-person',
            groups: [
              {
                assigneeId: 'u1',
                assigneeDisplayName: '林晨',
                taskCount: 1,
                overdueCount: 1,
                needsReassignmentCount: 0,
                spanStart: '2026-11-10',
                spanEnd: '2026-11-18',
                overlapDays: 0,
                itemsTruncated: false,
                items: [baseRow],
              },
            ],
          }
        }
        return { ...dateInfo, presentation: 'gantt', groupBy: 'task', from, to, totalCount: 1, items: [baseRow], nextCursor: null }
      }
      return { ...dateInfo, items: [baseRow], totalCount: 1, page: 1, pageSize: 20, totalPages: 1 }
    })

    const root = mount(() =>
      h(TaskPanel, {
        scope: 'p1',
        meId: 'u1',
        writableProjects: [{ id: 'p1', name: '核心后端' }],
      }),
    )
    await flush()

    // Switch to gantt view
    root.querySelector<HTMLButtonElement>('.view-trigger')!.click()
    await flush()
    Array.from(root.querySelectorAll<HTMLButtonElement>('.view-menu-item')).find(b => b.textContent?.includes('甘特图'))!.click()
    await flush()

    // Switch to week range
    button(root, '周').click()
    await flush()

    // Switch to by-assignee mode -> must send groupBy=assignee AND preserve week range from/to
    button(root, '按人').click()
    await flush()
    const assigneeCall = mock.mock.calls.find(([p]) => p.includes('groupBy=assignee'))?.[0]
    expect(assigneeCall).toBeTruthy()
    expect(assigneeCall).toContain('from=2026-11-16')
    expect(assigneeCall).toContain('to=2026-11-22')
    expect(root.textContent).toContain('林晨')
    expect(root.textContent).toContain('加载更多负责人')

    // Load more assignees
    button(root, '加载更多负责人').click()
    await flush()
    expect(root.textContent).toContain('林晨')
    expect(root.textContent).toContain('周明')
    expect(root.textContent).toContain('第二页负责人的任务')

    // Switch back to by-task -> preserves week range
    button(root, '按任务').click()
    await flush()
    const lastTaskGanttCall = mock.mock.calls.filter(([p]) => p.includes('presentation=gantt')).pop()![0]
    expect(lastTaskGanttCall).toContain('groupBy=task')
    expect(lastTaskGanttCall).toContain('from=2026-11-16')
    expect(lastTaskGanttCall).toContain('to=2026-11-22')
  })
})
