import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { layoutState } from '../mobile/layout'

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }))

vi.mock('../api', () => ({
  api: apiMock,
  ApiError: class ApiError extends Error {
    status: number
    constructor(status: number, message: string) {
      super(message)
      this.status = status
    }
  },
  onSessionExpired: () => () => {},
}))

import TaskPanel from './TaskPanel.vue'

const PROJECT_A = '11111111-1111-1111-1111-111111111111'
const PROJECT_B = '22222222-2222-2222-2222-222222222222'
const ME_ID = '33333333-3333-3333-3333-333333333333'

async function flush() {
  for (let i = 0; i < 4; i++) {
    await Promise.resolve()
    await nextTick()
  }
  await new Promise(resolve => setTimeout(resolve, 0))
  await nextTick()
}

function makeTaskListResponse(canCreateTask = true) {
  return {
    items: [
      {
        taskId: 't-1',
        projectId: PROJECT_A,
        projectName: '知识库',
        title: '验证手机任务首屏',
        status: 'todo',
        statusName: '待办',
        statusCategory: 'todo',
        statusColor: 'gray',
        assigneeDisplayName: '祁成隆',
        dueDate: '2026-11-30',
        isOverdue: false,
        estimatedPoints: 3,
        spentPoints: 0,
        tags: ['前端'],
      },
    ],
    totalCount: 1,
    page: 1,
    pageSize: 20,
    totalPages: 1,
    canCreateTask,
    businessDate: '2026-11-22',
    nextBusinessDayAt: '2026-11-23T00:00:00+08:00',
  }
}

describe('TaskPanel compact two-row toolbar, filter BottomSheet draft & columns entry (S3)', () => {
  const apps: App[] = []
  const originalLevel = layoutState.level

  beforeEach(() => {
    vi.clearAllMocks()
    layoutState.level = 'compact'
  })

  afterEach(() => {
    while (apps.length) apps.pop()?.unmount()
    document.body.innerHTML = ''
    document.body.style.overflow = ''
    layoutState.level = originalLevel
  })

  function mockDefaultApi(canCreateTask = true) {
    const taskListCalls: string[] = []
    apiMock.mockImplementation(async (path: string) => {
      if (path.includes('/preferences/tasks-list')) {
        return {
          columns: [
            { key: 'title', visible: true, locked: true },
            { key: 'status', visible: true },
            { key: 'assignee', visible: true },
            { key: 'dueDate', visible: true },
          ],
          pageSize: 20,
          updatedAt: null,
        }
      }
      if (path.includes('/requirements')) {
        return {
          items: [{ requirementId: 'req-1', title: '响应式规范需求' }],
          totalCount: 1,
        }
      }
      if (path.includes('/assignee-filter')) {
        return { items: [{ id: ME_ID, displayName: '祁成隆' }], nextCursor: null }
      }
      if (path.includes('/tasks/tags')) {
        return { items: [{ tag: '前端', count: 5 }, { tag: '设计', count: 2 }] }
      }
      if (path.includes('/tasks?')) {
        taskListCalls.push(path)
        return makeTaskListResponse(canCreateTask)
      }
      return { items: [] }
    })
    return taskListCalls
  }

  it('shows two-row toolbar, exact filter counts for project vs all scope, draft cancel/reset/apply single fetch, and closes on scope change', async () => {
    const taskCalls = mockDefaultApi(true)
    const scope = ref(PROJECT_A)
    const meId = ref(ME_ID)

    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(TaskPanel, {
        scope: scope.value,
        meId: meId.value,
        writableProjects: [{ id: PROJECT_A, name: '知识库' }, { id: PROJECT_B, name: '运维' }],
      }),
    })
    apps.push(app)
    app.mount(host)
    await flush()

    expect(host.querySelector('.task-toolbar.is-compact-bar')).toBeTruthy()
    expect(host.querySelector('.compact-primary-row .create-btn')?.textContent?.trim()).toBe('新建任务')
    const filterTrigger = host.querySelector('.filter-sheet-trigger') as HTMLButtonElement
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 2')
    expect(taskCalls.length).toBe(1)

    // Open filter BottomSheet and mutate draft, then cancel via Escape -> no fetch & count unchanged
    filterTrigger.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet-footer')).toBeTruthy()

    const statusSelect = document.body.querySelector('select[aria-label="筛选状态"]') as HTMLSelectElement
    statusSelect.value = 'all'
    statusSelect.dispatchEvent(new Event('change'))
    const overdueBtn = Array.from(document.body.querySelectorAll('.sheet-quick-toggles button')).find(b =>
      b.textContent?.includes('仅逾期'),
    ) as HTMLButtonElement
    overdueBtn.click()
    await flush()

    // Dismiss via Escape -> draft discarded, zero additional query
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(document.body.querySelector('.mobile-sheet')).toBeNull()
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 2')
    expect(taskCalls.length).toBe(1)

    // Reopen, toggle multiple filters + 2 tags (tags count as 1 group), apply -> single fetch
    filterTrigger.click()
    await flush()
    const overdueBtn2 = Array.from(document.body.querySelectorAll('.sheet-quick-toggles button')).find(b =>
      b.textContent?.includes('仅逾期'),
    ) as HTMLButtonElement
    overdueBtn2.click()
    const tagBtns = Array.from(document.body.querySelectorAll('.sheet-tag-list .tag-option-btn')) as HTMLButtonElement[]
    tagBtns[0].click()
    tagBtns[1].click()
    await flush()
    // Draft edits do not trigger fetch before apply
    expect(taskCalls.length).toBe(1)

    const applyBtn = document.body.querySelector('.sheet-apply-btn') as HTMLButtonElement
    applyBtn.click()
    await flush()
    expect(taskCalls.length).toBe(2)
    // open (1) + descendants (1) + overdue (1) + tags (1) = 4
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 4')
    expect(taskCalls[1]).toContain('overdue=true')
    expect(taskCalls[1]).toContain('tags=')

    // Clear all filters (status=all, descendants=false, overdue=false, clear tags) -> count 0 => "筛选"
    filterTrigger.click()
    await flush()
    const statusSel2 = document.body.querySelector('select[aria-label="筛选状态"]') as HTMLSelectElement
    statusSel2.value = 'all'
    statusSel2.dispatchEvent(new Event('change'))
    const descBtn = Array.from(document.body.querySelectorAll('.sheet-quick-toggles button')).find(b =>
      b.textContent?.includes('含子项目'),
    ) as HTMLButtonElement
    descBtn.click()
    const ovBtn3 = Array.from(document.body.querySelectorAll('.sheet-quick-toggles button')).find(b =>
      b.textContent?.includes('仅逾期'),
    ) as HTMLButtonElement
    ovBtn3.click()
    ;(document.body.querySelector('.tag-clear-btn') as HTMLButtonElement).click()
    await flush()
    ;(document.body.querySelector('.sheet-apply-btn') as HTMLButtonElement).click()
    await flush()
    expect(filterTrigger.textContent?.trim()).toBe('筛选')

    // Reopen, click Reset -> restores draft defaults without fetching yet; then Apply -> back to count 2
    filterTrigger.click()
    await flush()
    const beforeResetCalls = taskCalls.length
    const resetBtn = Array.from(document.body.querySelectorAll('.mobile-sheet-footer button')).find(b =>
      b.textContent?.trim() === '重置',
    ) as HTMLButtonElement
    resetBtn.click()
    await flush()
    expect(taskCalls.length).toBe(beforeResetCalls)
    ;(document.body.querySelector('.sheet-apply-btn') as HTMLButtonElement).click()
    await flush()
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 2')

    // Switch scope to 'all' while sheet is open -> closes sheet and count drops to 1 (no descendants toggle)
    filterTrigger.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet')).toBeTruthy()
    scope.value = 'all'
    await flush()
    expect(document.body.querySelector('.mobile-sheet')).toBeNull()
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 1')
  })

  it('moves 列设置 into compact view menu for list view only and hides create button for read-only users', async () => {
    mockDefaultApi(false)
    const host = document.createElement('div')
    document.body.appendChild(host)
    const app = createApp({
      render: () => h(TaskPanel, {
        scope: PROJECT_A,
        meId: ME_ID,
        writableProjects: [],
      }),
    })
    apps.push(app)
    app.mount(host)
    await flush()

    expect(host.querySelector('.create-btn')).toBeNull()

    // Open view menu -> 列设置 visible in list view
    const viewTrigger = host.querySelector('.view-trigger') as HTMLButtonElement
    viewTrigger.click()
    await flush()
    const colItem = host.querySelector('.view-menu-columns-item') as HTMLButtonElement
    expect(colItem).toBeTruthy()

    // Open columns sheet
    colItem.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet .columns-list')).toBeTruthy()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()

    // Switch to status board -> 列设置 hidden
    viewTrigger.click()
    await flush()
    const statusViewBtn = Array.from(host.querySelectorAll('.view-menu-item')).find(b =>
      b.textContent?.includes('按状态分桶'),
    ) as HTMLButtonElement
    statusViewBtn.click()
    await flush()

    viewTrigger.click()
    await flush()
    expect(host.querySelector('.view-menu-columns-item')).toBeNull()
  })
})
