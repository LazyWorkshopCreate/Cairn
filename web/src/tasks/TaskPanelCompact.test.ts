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

describe('TaskPanel compact compact toolbar, filter BottomSheet draft & columns entry (S3)', () => {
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

  it('shows compact toolbar, exact filter counts for project vs all scope, draft cancel/reset/apply single fetch, and closes on scope change', async () => {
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
    expect(host.querySelector('.task-toolbar .create-btn')?.textContent?.trim()).toBe('新建任务')
    const filterTrigger = host.querySelector('.filter-sheet-trigger') as HTMLButtonElement
    expect(filterTrigger.textContent?.trim()).toBe('筛选')
    expect(taskCalls.length).toBe(1)

    // Open filter BottomSheet and mutate draft, then cancel via Escape -> no fetch & count unchanged
    filterTrigger.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet-footer')).toBeTruthy()

    const statusSelect = document.body.querySelector('select[aria-label="筛选状态"]') as HTMLSelectElement
    expect(statusSelect.value).toBe('all')
    statusSelect.value = 'open'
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
    expect(filterTrigger.textContent?.trim()).toBe('筛选')
    expect(taskCalls.length).toBe(1)

    // Reopen, toggle multiple filters + 2 tags (tags count as 1 group), apply -> single fetch
    filterTrigger.click()
    await flush()
    const draftStatus = document.body.querySelector<HTMLSelectElement>('select[aria-label="筛选状态"]')!
    expect(draftStatus.value).toBe('all')
    draftStatus.value = 'open'
    draftStatus.dispatchEvent(new Event('change'))
    const limitScope = Array.from(document.body.querySelectorAll('.sheet-quick-toggles button')).find(b =>
      b.textContent?.includes('含子项目'),
    ) as HTMLButtonElement
    limitScope.click()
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
    // open (1) + project only (1) + overdue (1) + tags (1) = 4
    expect(filterTrigger.textContent?.trim()).toBe('筛选 · 4')
    expect(taskCalls[1]).toContain('overdue=true')
    expect(taskCalls[1]).toContain('tags=')

    // Clear all filters (status=all, descendants=true, overdue=false, clear tags) -> count 0 => "筛选"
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

    // Reopen, click Reset -> restores draft defaults without fetching yet; then Apply -> back to count 0
    filterTrigger.click()
    await flush()
    const beforeResetCalls = taskCalls.length
    ;(document.body.querySelector('.sheet-quick-toggles button') as HTMLButtonElement).click()
    await flush()
    const resetBtn = Array.from(document.body.querySelectorAll('.mobile-sheet-footer button')).find(b =>
      b.textContent?.trim() === '重置',
    ) as HTMLButtonElement
    resetBtn.click()
    await flush()
    expect(taskCalls.length).toBe(beforeResetCalls)
    ;(document.body.querySelector('.sheet-apply-btn') as HTMLButtonElement).click()
    await flush()
    expect(filterTrigger.textContent?.trim()).toBe('筛选')

    // Switch scope while the sheet is open -> discards its draft and hides project-only toggle
    filterTrigger.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet')).toBeTruthy()
    scope.value = 'all'
    await flush()
    expect(document.body.querySelector('.mobile-sheet')).toBeNull()
    expect(filterTrigger.textContent?.trim()).toBe('筛选')
    filterTrigger.click()
    await flush()
    expect(document.body.querySelector('.sheet-quick-toggles')?.textContent).not.toContain('含子项目')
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
    viewTrigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true }))
    expect(document.activeElement).toBe(colItem)
    colItem.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }))
    expect(document.activeElement).toBe(host.querySelector('.view-menu-item'))
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()
    expect(document.activeElement).toBe(viewTrigger)
    expect(host.querySelector('.view-menu')).toBeNull()
    viewTrigger.click()
    await flush()

    // Open columns sheet
    host.querySelector<HTMLButtonElement>('.view-menu-columns-item')!.click()
    await flush()
    expect(document.body.querySelector('.mobile-sheet .columns-list')).toBeTruthy()
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()

    // Switch to status board -> 列设置 hidden
    viewTrigger.click()
    await flush()
    const statusViewBtn = Array.from(host.querySelectorAll('.view-menu-item')).find(b =>
      b.textContent?.includes('看板'),
    ) as HTMLButtonElement
    statusViewBtn.click()
    await flush()

    viewTrigger.click()
    await flush()
    expect(host.querySelector('.view-menu-columns-item')).toBeNull()
  })
})
