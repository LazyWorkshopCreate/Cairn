import { createApp, defineComponent, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, raw } from '../api'
import TaskDocPicker from './TaskDocPicker.vue'
import TaskFormDialog from './TaskFormDialog.vue'
import TaskPanel from './TaskPanel.vue'
import TaskStatusBoard from './TaskStatusBoard.vue'
import TaskGanttView from './TaskGanttView.vue'
import ReportSpecEditor from './ReportSpecEditor.vue'
import type { Catalog, Spec } from './analyticsApi'
import {
  clearTaskListPreferencesCache,
  defaultTaskListPreferences,
  gitReferenceExternalUrl,
  normalizeGitRepositoryUrl,
  setCachedTaskListPreferences,
  type Detail,
  type TaskKey,
  type Row,
  windowFor,
} from './tasksApi'

vi.mock('../api',async original=>({...await original<typeof import('../api')>(),api:vi.fn(),raw:vi.fn()}))
vi.mock('element-plus',async()=>{
  const {defineComponent,h}=await import('vue')
  return {ElDialog:defineComponent({inheritAttrs:false,props:['title','modelValue','beforeClose'],emits:['update:modelValue'],setup(props,{slots,emit}){
    return ()=>h('section',{role:'dialog','aria-label':props.title,'data-visible':String(props.modelValue!==false)},[h('button',{type:'button',class:'el-dialog__headerbtn','aria-label':'Close',onClick:()=>props.beforeClose?props.beforeClose(()=>{}):emit('update:modelValue',false)}),slots.default?.(),slots.footer?.()])
  }})}
})
vi.mock('../SourceEditor.vue',async()=>{
  const {defineComponent,h}=await import('vue')
  return {default:defineComponent({
    props:['modelValue','language','readonly','lineWrapping','compact'],
    emits:['update:modelValue'],
    setup(props,{emit,expose}){
      expose({scrollToRatio:()=>{},focus:()=>{},wrapSelection:()=>{},insertLinePrefix:()=>{},insertLink:()=>{},insertMath:()=>{},insertHtmlTag:()=>{},undo:()=>{},redo:()=>{}})
      return ()=>h('textarea',{value:props.modelValue,disabled:props.readonly,'data-language':props.language,onInput:(e:Event)=>emit('update:modelValue',(e.target as HTMLTextAreaElement).value)})
    }
  })}
})
const mock=vi.mocked(api)
const mockRaw=vi.mocked(raw)
const parent='parent', child='child', me='person-1', members=[{id:child,name:'结算组'}]
const base:Row={projectId:child,projectName:'结算组',taskId:'t1',title:'核对退款',assigneeId:me,assigneeDisplayName:'小李',
  status:'todo',dueDate:'2026-11-20',plannedStartDate:null,isOverdue:false,needsReassignment:false,version:1,etag:'"task-t1-1"',
  latestProgress:null,updatedAt:'2026-11-18T02:00:00Z',webUrl:'/tasks/child/t1'}
function full(row:Row=base):Detail {return {...row,description:'原先说明',createdAt:row.updatedAt,createdBy:me,
  closedAt:null,closedBy:null,closedChannel:null,cancelReason:null,canWrite:true,references:[]}}
const dateInfo={businessDate:'2026-11-18',nextBusinessDayAt:'2026-11-18T16:00:00Z',canCreateTask:true}
const apps:App[]=[]
function mount(render:()=>ReturnType<typeof h>){
  const root=document.createElement('div');document.body.append(root)
  const app=createApp(defineComponent({setup:()=>render}));app.mount(root);apps.push(app);return root
}
async function flush(){for(let i=0;i<3;i++){await Promise.resolve();await nextTick()}}
function button(root:HTMLElement,text:string){
  const found=Array.from(root.querySelectorAll('button')).find(b=>b.textContent?.trim()===text)
  if(!found)throw new Error('没有按钮 '+text+': '+root.textContent)
  return found
}
async function switchView(root:HTMLElement,name:'列表'|'看板'|'甘特图'){
  button(root, name).click()
  await flush()
}
function change(root:HTMLElement,selector:string,value:string,event='input'){
  const field=root.querySelector<HTMLInputElement|HTMLSelectElement|HTMLTextAreaElement>(selector)!
  field.value=value;field.dispatchEvent(new Event(event,{bubbles:true}))
}
const writes=()=>mock.mock.calls.filter(([,init])=>init?.method==='POST'||init?.method==='PATCH')
const payload=(i:number)=>JSON.parse(writes()[i]![1]!.body as string)
const tag=(i:number)=>new Headers(writes()[i]![1]!.headers).get('If-Match')
function submit(root:HTMLElement){root.querySelector('form')!.dispatchEvent(new Event('submit',{bubbles:true,cancelable:true}))}
beforeEach(()=>{mock.mockReset();mockRaw.mockReset();clearTaskListPreferencesCache()})
afterEach(()=>{for(const app of apps.splice(0))app.unmount();document.body.replaceChildren()})

describe('任务工作区',()=>{
  it('保留项目、负责人范围与视图，分桶分页只追加当前桶，关闭详情回到原汇总',async()=>{
    const active=ref<TaskKey|null>(null)
    mock.mockImplementation(async path=>{
      const url=new URL(path,'http://test'), p=url.searchParams
      if(url.pathname.endsWith('/preferences/tasks-list'))return {columns:[],pageSize:20,updatedAt:null}
      if(url.pathname.endsWith('assignee-filter') || url.pathname.endsWith('/tasks/tags') || url.pathname.endsWith('/requirements'))return {items:[],nextCursor:null}
      if(url.pathname.endsWith('events'))return {items:[],nextBeforeVersion:null}
      if(url.pathname.endsWith('/t1'))return full()
      if(p.get('presentation')==='status'){
        if(p.has('cursor'))return {...dateInfo,buckets:[{status:'todo',items:[{...base,taskId:'t2',title:'第二项'}],totalCount:2,nextCursor:null}]}
        return {...dateInfo,buckets:[{status:'todo',totalCount:2,items:[base],nextCursor:'one'},
          {status:'in_progress',totalCount:1,items:[{...base,taskId:'t3',title:'正在交付'}],nextCursor:null}]}
      }
      if(p.get('presentation')==='gantt')return {...dateInfo,from:p.get('from')||'2026-11-01',to:p.get('to')||'2026-11-30',totalCount:1,items:[base]}
      return {...dateInfo,items:[base],totalCount:1,page:1,pageSize:20,totalPages:1,nextCursor:null}
    })
    const root=mount(()=>h(TaskPanel,{scope:parent,meId:me,writableProjects:members,detail:active.value,
      onOpenTask:(projectId:string,taskId:string)=>{active.value={projectId,taskId}},onCloseTask:()=>{active.value=null}}))
    await flush()
    button(root, '筛选').click()
    await flush()
    const arrangeSelect = root.querySelector<HTMLSelectElement>('select[aria-label="按安排筛选"]')!
    arrangeSelect.value = me
    arrangeSelect.dispatchEvent(new Event('change', { bubbles: true }))
    button(root, '应用筛选').click()
    await flush()
    await switchView(root,'甘特图')
    button(root,'周').click();await flush()
    expect(mock.mock.calls.some(([path])=>path.includes('presentation=gantt')&&path.includes('from=2026-11-16')&&path.includes('to=2026-11-22'))).toBe(true)
    await switchView(root,'看板');button(root,'更多待办任务').click();await flush()
    expect(root.textContent).toContain('第二项');expect(root.textContent).toContain('正在交付')
    const continuation=mock.mock.calls.find(([p])=>p.includes('cursor=one'))![0]
    const url=new URL(continuation,'http://test')
    expect(url.pathname).toBe('/v1/projects/parent/tasks');expect(url.searchParams.get('assigneeId')).toBe(me)
    expect(url.searchParams.get('bucketStatus')).toBe('todo');expect(url.searchParams.has('from')).toBe(false)
    button(root,'核对退款').click();await flush()
    expect(active.value).toEqual({projectId:child,taskId:'t1'})
    const dialog=root.querySelector<HTMLElement>('[role=dialog]')!
    expect([...dialog.querySelectorAll('button')].some(b=>b.textContent?.trim()==='关闭')).toBe(false)
    dialog.querySelector<HTMLButtonElement>('.el-dialog__headerbtn')!.click();await flush()
    expect(root.querySelector('[role=dialog]')).toBeNull()
    expect(root.querySelector('.view-segment [aria-pressed=true]')?.textContent).toContain('看板')
    expect(root.textContent).toContain('第二项')
  })

  it('uses scoped project and assignee names in report filters and trims multiline values', async () => {
    const spec = ref<Spec>({ schemaVersion: 1, source: 'tasksCurrent', metric: 'taskCount', presentation: 'number',
      groupBy: [], filters: [{ field: 'projectId', op: 'eq' }, { field: 'assigneeId', op: 'in', values: [] },
        { field: 'status', op: 'eq' }, { field: 'component', op: 'in', values: [] }] })
    const catalog: Catalog = { businessTimeZone: 'Asia/Shanghai', metrics: [{ source: 'tasksCurrent', metric: 'taskCount',
      groupBy: [], filters: ['projectId', 'assigneeId', 'status', 'component'], dateField: 'dueDate',
      grains: ['day', 'week'], presentations: ['number'], timeRanges: ['from/to'] }] }
    vi.mocked(raw).mockResolvedValueOnce(new Response(JSON.stringify({ nodes: [
      { id: parent, name: '交付', parentId: null }, { id: child, name: '结算组', parentId: parent },
      { id: 'other', name: '无关项目', parentId: null }
    ] })))
    mock.mockResolvedValue({ items: [{ id: me, displayName: '小李' }], nextCursor: null })
    const root = mount(() => h(ReportSpecEditor, { catalog, scope: parent, modelValue: spec.value,
      'onUpdate:modelValue': next => { spec.value = next } }))
    await flush()
    expect(root.textContent).toContain('结算组')
    expect(root.textContent).toContain('小李')
    expect(root.textContent).toContain('进行中')
    expect(root.textContent).not.toContain('无关项目')
    const options = root.querySelector<HTMLSelectElement>('select[multiple]')!
    options.options[0]!.selected = true
    options.dispatchEvent(new Event('change', { bubbles: true }))
    change(root, 'textarea', ' first  \n\n second \n', 'change')
    expect(spec.value.filters[1]?.values).toEqual([me])
    expect(spec.value.filters[3]?.values).toEqual(['first', 'second'])
  })

  it('silently redacts an unbound document on the next access check while preserving the task draft', async () => {
    const verification = ref(0)
    let readable = true
    let historyUnavailable = false
    const workspaceId = 'ce364c13-e0d0-468f-b524-853442602b4f'
    const nodeId = '89843ab9-f97f-430f-91d6-e202e62c6355'
    const documentPath = `/knowledge/${workspaceId}/file/${nodeId}`
    const reference = {
      referenceId: 'other-document', kind: 'document', workspaceId, nodeId, webUrl: 'https://work.example.test' + documentPath,
      ...(readable ? { accessible: true, name: '外部知识库纪要' } : { accessible: false, label: '无权访问该文档' })
    }
    const key = { projectId: child, taskId: base.taskId }
    mock.mockImplementation(async path => {
      if (path.includes('assignee-filter')) return { items: [], nextCursor: null }
      const current = readable ? reference : { referenceId: reference.referenceId, kind: 'document', accessible: false, label: '无权访问该文档' }
      if (path.includes('/events') && historyUnavailable) throw new TypeError('network unavailable')
      if (path.includes('/events')) return {
        items: [{ version: 1, kind: 'created', actorId: me, channel: 'web', at: base.updatedAt,
          changes: { fields: {}, addedReferences: [current], removedReferences: [] } }],
        nextBeforeVersion: null
      }
      if (path.endsWith('/t1')) return { ...full(), references: [current] }
      return { ...dateInfo, items: [base] }
    })
    mockRaw.mockImplementation(async (path, init) => {
      const value = await mock(path, init)
      const etag = readable ? 'W/"visible"' : 'W/"redacted"'
      return new Headers(init?.headers).get('If-None-Match') === etag
        ? new Response(null, { status: 304 })
        : new Response(JSON.stringify(value), { headers: { ETag: etag } })
    })
    const root = mount(() => h(TaskPanel, { scope: parent, meId: me, writableProjects: members,
      detail: key, taskVerification: verification.value }))
    await flush()
    expect(root.textContent?.match(/外部知识库纪要/g)).toHaveLength(2)
    const link = root.querySelector<HTMLAnchorElement>(`a[href="${documentPath}"]`)
    expect(link?.target).toBe('_blank')
    expect(link?.rel).toBe('noopener noreferrer')
    expect(root.querySelectorAll('[role="dialog"][data-visible="true"]')).toHaveLength(1)
    button(root, '追加进展').click()
    await flush()
    expect(root.querySelector('[role="dialog"][aria-label="任务详情"]')?.getAttribute('data-visible')).toBe('false')
    expect(root.querySelector('[role="dialog"][aria-label="追加任务动态"]')?.getAttribute('data-visible')).toBe('true')
    expect(root.querySelectorAll('[role="dialog"][data-visible="true"]')).toHaveLength(1)
    change(root, 'textarea', '未保存的跟进')

    verification.value++
    await vi.waitFor(() => expect(mockRaw).toHaveBeenCalledTimes(2))
    await flush()
    verification.value++
    await vi.waitFor(() => expect(mockRaw).toHaveBeenCalledTimes(4))
    for (const [, options] of mockRaw.mock.calls.slice(2)) {
      expect(new Headers(options?.headers).get('If-None-Match')).toBe('W/"visible"')
    }
    await flush()
    expect(root.textContent?.match(/外部知识库纪要/g)).toHaveLength(3)
    expect(root.querySelector('textarea')?.value).toBe('未保存的跟进')

    readable = false
    historyUnavailable = true
    verification.value++
    await vi.waitFor(() => expect(root.textContent).not.toContain('外部知识库纪要'))
    expect(root.querySelector(`a[href="${documentPath}"]`)).toBeNull()
    expect(root.textContent?.match(/无权访问该文档/g)).toHaveLength(3)
    expect(root.querySelector('textarea')?.value).toBe('未保存的跟进')
    await vi.waitFor(() => expect(button(root, '重试读取动态')).not.toBeNull())
    historyUnavailable = false
    button(root, '重试读取动态').click()
    await vi.waitFor(() => expect(root.textContent).not.toContain('重试读取动态'))
    expect(root.textContent).not.toContain('外部知识库纪要')
  })

  it('discards an in-flight task page from the previous scope while hidden', async () => {
    const scope = ref('old'), hidden = ref(false)
    let finish: ((value: unknown) => void) | undefined
    mock.mockImplementation(path => {
      if (path.includes('assignee-filter')) return Promise.resolve({ items: [], nextCursor: null })
      if (path.startsWith('/v1/projects/old/')) return new Promise(resolve => { finish = resolve })
      return Promise.resolve({ ...dateInfo, items: [{ ...base, title: '新项目任务' }] })
    })
    const root = mount(() => h(TaskPanel, { scope: scope.value, meId: me, writableProjects: members, overlayOnly: hidden.value }))
    await flush()
    hidden.value = true
    scope.value = 'new'
    await flush()
    finish?.({ ...dateInfo, items: [base] })
    await flush()
    hidden.value = false
    await flush()
    expect(root.textContent).not.toContain(base.title)
    expect(root.textContent).toContain('新项目任务')
  })

  it('serializes history pagination with verification and discards a previous task response after denial', async () => {
    const verification = ref(0)
    const detail = ref({ projectId: child, taskId: base.taskId })
    const history = { items: [], nextBeforeVersion: base.version }
    const etag = 'W/"task-snapshot"'
    let deferDetail = false
    let completeDetail: ((response: Response) => void) | undefined
    let completeHistory: ((response: Response) => void) | undefined
    mock.mockImplementation(async path => {
      if (path.endsWith('/t2')) throw new ApiError(403, '无权访问')
      if (path.includes('/events')) return history
      if (path.endsWith('/t1')) return full()
      return { ...dateInfo, items: [base] }
    })
    mockRaw.mockImplementation(async path => {
      if (deferDetail && path.endsWith('/t1')) {
        return new Promise<Response>(resolve => { completeDetail = resolve })
      }
      if (path.includes('/events')) {
        return new Promise<Response>(resolve => { completeHistory = resolve })
      }
      return new Response(JSON.stringify(await mock(path)), { headers: { ETag: etag } })
    })

    const root = mount(() => h(TaskPanel, { scope: parent, meId: me, writableProjects: members,
      detail: detail.value, taskVerification: verification.value }))
    await vi.waitFor(() => expect(root.textContent).toContain('原先说明'))
    verification.value++
    await vi.waitFor(() => expect(completeHistory).toBeDefined())
    expect(button(root, '更早动态').disabled).toBe(true)
    completeHistory!(new Response(JSON.stringify(history), { headers: { ETag: etag } }))
    await vi.waitFor(() => expect(button(root, '更早动态').disabled).toBe(false))
    deferDetail = true
    verification.value++
    await vi.waitFor(() => expect(completeDetail).toBeDefined())
    expect(new Headers(mockRaw.mock.calls[2]?.[1]?.headers).get('If-None-Match')).toBe(etag)
    expect(button(root, '更早动态').disabled).toBe(true)
    detail.value = { projectId: child, taskId: 't2' }
    await vi.waitFor(() => expect(mock.mock.calls.some(([path]) => path.endsWith('/t2'))).toBe(true))
    await vi.waitFor(() => expect(root.textContent).not.toContain('原先说明'))
    completeDetail!(new Response(null, { status: 304 }))
    await flush()
    expect(root.textContent).not.toContain('原先说明')
  })

  it('focus silently refreshes stale task rows and does not fetch hidden lists', async () => {
    const hidden = ref(false)
    const revision = ref(0)
    let clock = Date.now()
    const now = vi.spyOn(Date, 'now').mockImplementation(() => clock)
    let release: (() => void) | undefined
    let listRequests = 0
    mock.mockImplementation(async path => {
      if (path.includes('/preferences/tasks-list')) return { columns: [], pageSize: 20, updatedAt: null }
      if (path.includes('assignee-filter')) return { items: [{ id: me, displayName: '小李' }], nextCursor: null }
      if (path.includes('/requirements') || path.includes('/tasks/tags')) return { items: [] }
      listRequests++
      if (listRequests === 3) {
        await new Promise<void>(resolve => { release = resolve })
        return { ...dateInfo, items: [{ ...base, title: '同事已更新' }], totalCount: 1, page: 1, pageSize: 20, totalPages: 1 }
      }
      return { ...dateInfo, items: [base], totalCount: 1, page: 1, pageSize: 20, totalPages: 1 }
    })
    try {
      const root = mount(() => h(TaskPanel, { scope: parent, meId: me, writableProjects: members,
        overlayOnly: hidden.value, permissionRevision: revision.value }))
      await flush()
      button(root, '筛选').click()
      await flush()
      const picker = Array.from(root.querySelectorAll('select')).find(select => select.getAttribute('aria-label') === '按安排筛选')!
      picker.value = me
      picker.dispatchEvent(new Event('change', { bubbles: true }))
      button(root, '应用筛选').click()
      await flush()
      clock += 31_000
      window.dispatchEvent(new Event('focus'))
      await flush()
      expect(listRequests).toBe(3)
      expect(root.textContent).toContain('核对退款')
      release?.()
      await flush()
      expect(root.textContent).toContain('同事已更新')
      hidden.value = true
      await flush()
      clock += 31_000
      window.dispatchEvent(new Event('focus'))
      window.dispatchEvent(new Event('online'))
      await flush()
      expect(listRequests).toBe(3)
      hidden.value = false
      await flush()
      expect(listRequests).toBe(4)
      expect(mock.mock.calls.some(([path]) => path.includes('assigneeId=' + me))).toBe(true)
    } finally { now.mockRestore() }
  })

  it('看板拖放预选工作流目标，读取权限和必填附言、明确保存后才写一次', async () => {
    let resolveDetail!: (value: Detail) => void
    const row = { ...base, estimatedPoints: 5, spentPoints: 2 }
    mock.mockImplementation(async (path, init) => {
      if (path.includes('/preferences/tasks-list')) return defaultTaskListPreferences()
      if (init?.method === 'PATCH') return { projectId: child, taskId: base.taskId }
      if (path.endsWith('/t1')) return new Promise<Detail>(resolve => { resolveDetail = resolve })
      if (path.includes('presentation=status')) return { ...dateInfo, buckets: [
        { status: 'todo', totalCount: 1, items: [row], nextCursor: null },
        { status: 'accepted', statusCategory: 'done', statusName: '已验收', totalCount: 0, items: [], nextCursor: null },
      ] }
      return { ...dateInfo, items: [row], totalCount: 1, page: 1, pageSize: 20, totalPages: 1, nextCursor: null }
    })
    const root = mount(() => h(TaskPanel, { scope: parent, meId: me, writableProjects: members }))
    await flush()
    await switchView(root, '看板')
    const card = root.querySelector<HTMLElement>('.task-card')!
    expect(card.getAttribute('draggable')).toBe('true')
    card.dispatchEvent(new Event('dragstart'))
    root.querySelectorAll('.bucket')[1]!.dispatchEvent(new Event('drop', { cancelable: true }))
    await flush()
    expect(button(root, '保存').disabled).toBe(true)
    expect(writes()).toHaveLength(0)
    resolveDetail({ ...full(row), allowedTransitions: [
      { to: 'accepted', name: '已验收', category: 'done', color: 'green', requireNote: true },
    ] })
    await flush()
    expect(root.querySelector<HTMLSelectElement>('.transition-target select')?.value).toBe('accepted')
    expect(root.textContent).toContain('完成时将补记 3 点，累计消耗 5 点')
    submit(root)
    await flush()
    expect(root.textContent).toContain('此状态流转要求填写附言')
    expect(writes()).toHaveLength(0)
    change(root, 'textarea', '验收记录')
    submit(root)
    await flush()
    expect(tag(0)).toBe(base.etag)
    expect(payload(0)).toMatchObject({ kind: 'transition', to: 'accepted', note: '验收记录' })
    await switchView(root, '列表')
    await switchView(root, '看板')
    expect(writes()).toHaveLength(1)
  })

  it('拖至不可直达的状态不会选中其他目标，重开会提示保留点数', async () => {
    const row = { ...base, status: 'done', spentPoints: 3 }
    const detail = { ...full(row), allowedTransitions: [
      { to: 'review', name: '待复核', category: 'in_progress', color: 'blue', requireNote: false },
    ] }
    mock.mockResolvedValue(detail)
    const root = mount(() => h(TaskFormDialog, {
      scope: parent, meId: me, projects: members, mode: 'transition', task: row, suggestedTransition: 'todo',
    }))
    await flush()
    expect(root.textContent).toContain('无法直接移至该状态')
    expect(button(root, '保存').disabled).toBe(true)
    expect(root.querySelector<HTMLSelectElement>('.transition-target select')?.value).toBe('')
    change(root, '.transition-target select', 'review', 'change')
    await flush()
    expect(root.textContent).toContain('重新打开会保留已消耗的 3 点')
    expect(button(root, '保存').disabled).toBe(false)
    button(root, '取消').click()
    await flush()
    expect(writes()).toHaveLength(0)
  })

  it('只读卡片不可拖放或流转，混合工作流仅允许逐项选择状态', async () => {
    const writable = ref<string[]>([])
    const transition = vi.fn()
    const root = mount(() => h(TaskStatusBoard, {
      buckets: [
        { status: 'todo', totalCount: 1, items: [base], nextCursor: null },
        { status: 'done', totalCount: 0, items: [], nextCursor: null },
      ],
      writableProjectIds: writable.value, mixedWorkflows: true, busy: false, onTransition: transition,
    }))
    const card = root.querySelector<HTMLElement>('.task-card')!
    expect(card.getAttribute('draggable')).toBe('false')
    expect(card.querySelector('.card-action-btn')).toBeNull()
    writable.value = [child]
    await flush()
    expect(card.getAttribute('draggable')).toBe('false')
    card.dispatchEvent(new Event('dragstart'))
    root.querySelectorAll('.bucket')[1]!.dispatchEvent(new Event('drop'))
    expect(transition).not.toHaveBeenCalled()
    card.querySelector<HTMLButtonElement>('.card-action-btn')!.click()
    expect(transition).toHaveBeenCalledWith(base)
  })

  it('卡片用展示的 etag，412 后保留附言并显式确认，再读两桶计数；同时补拉展示已有关联资料',async()=>{
    let moved=false
    const current={...base,title:'同事刚更新的标题',etag:'"task-t1-2"',version:2}
    const existingRef={referenceId:'ref-existing',kind:'document' as const,accessible:true,name:'既有设计文档',workspaceId:'w1',nodeId:'n1'}
    mock.mockImplementation(async(path,init)=>{
      if(path.includes('/preferences/tasks-list'))return {columns:[],pageSize:20,updatedAt:null}
      if(path.includes('assignee-filter'))return {items:[],nextCursor:null}
      if(init?.method==='PATCH'){
        if(writes().length===1)throw new ApiError(412,'version_conflict')
        moved=true;return {projectId:child,taskId:base.taskId}
      }
      if(path.endsWith('/t1'))return {...full(current),references:[existingRef]}
      if(path.includes('presentation=status'))return {...dateInfo,buckets:[
        {status:'todo',totalCount:moved?0:1,items:moved?[]:[base],nextCursor:null},
        {status:'in_progress',totalCount:moved?1:0,items:moved?[{...current,status:'in_progress'}]:[],nextCursor:null}]}
      return {...dateInfo,items:[base],totalCount:1,page:1,pageSize:20,totalPages:1,nextCursor:null}
    })
    const root=mount(()=>h(TaskPanel,{scope:parent,meId:me,writableProjects:members}))
    await flush();await switchView(root,'看板');root.querySelector<HTMLButtonElement>('.card-action-btn')!.click();await flush()
    // Hydrates and displays existing references from detail, without showing version-comparison banner or overwriting card ETag
    expect(root.textContent).toContain('既有设计文档')
    expect(root.textContent).not.toContain('请核对最新版本')
    expect(mock.mock.calls.filter(([p])=>p.endsWith('/t1'))).toHaveLength(1)
    change(root,'textarea','已完成交接核对');submit(root);await flush()
    expect(tag(0)).toBe(base.etag)
    expect(root.querySelector('textarea')!.value).toBe('已完成交接核对')
    expect(button(root,'保存').disabled).toBe(true)
    button(root,'读取最新版本以核对').click();await flush()
    expect(root.textContent).toContain(current.title);expect(writes()).toHaveLength(1)
    submit(root);await flush()
    expect(payload(1)).toEqual(payload(0));expect(tag(1)).toBe(current.etag)
    expect(root.querySelector('[role=dialog]')).toBeNull()
    expect([...root.querySelectorAll('h3')].map(e=>e.textContent?.replaceAll(' ',''))).toEqual(['待办0','进行中1'])
  })

  it('从需求拆分时保留分页外父需求，改选其他项目后只清除原项目关联', async () => {
    mock.mockResolvedValue({ items: [] })
    const root = mount(() => h(TaskFormDialog, {
      mode: 'create', scope: child, meId: me, projects: [...members, { id: parent, name: '父级' }],
      defaultRequirementId: 'outside-page', defaultRequirementTitle: '路线图说明',
    }))
    await flush()
    const selected = root.querySelector<HTMLSelectElement>('[data-field="requirementId"]')!
    expect(selected.value).toBe('outside-page')
    expect(selected.selectedOptions.item(0)?.textContent).toBe('路线图说明')
    change(root, '[data-field="title"]', '子任务草稿')
    change(root, '[data-field="projectId"]', parent, 'change')
    await flush()
    expect(selected.value).toBe('')
    expect(root.textContent).not.toContain('路线图说明')
    expect(root.querySelector<HTMLInputElement>('[data-field="title"]')?.value).toBe('子任务草稿')
  })

  it('丢失创建响应时以完全相同的请求重试；来源文档在该次创建内附上',async()=>{
    const saved=vi.fn()
    mock.mockImplementation(async(path,init)=>{
      if(path.includes('from-document-targets'))return [{id:child,name:'结算组',recommended:true}]
      if(path.includes('assignees'))return {items:[{id:me,displayName:'小李'}],nextCursor:null}
      if(init?.method==='POST'){
        if(writes().length===1)throw new TypeError('网络中断')
        return {projectId:child,taskId:'created'}
      }
      throw Error(path)
    })
    const root=mount(()=>h(TaskFormDialog,{mode:'create',scope:'all',projects:[],meId:me,onSaved:saved,
      source:{workspaceId:'w',nodeId:'d',name:'会议纪要'}}))
    await flush();change(root,'input[autofocus]','写周报');submit(root);await flush()
    expect(payload(0)).toMatchObject({assigneeId:null,plannedStartDate:null,dueDate:null})
    expect(payload(0).references.add).toEqual([{kind:'document',workspaceId:'w',nodeId:'d'}])
    expect(root.querySelector('fieldset')!.disabled).toBe(true)
    button(root,'重试原请求').click();await flush()
    expect(writes()).toHaveLength(2);expect(payload(0)).toEqual(payload(1))
    expect(saved).toHaveBeenCalledWith({projectId:child,taskId:'created'})
  })

  it('资料选择器优先项目关联知识库，全部目录读取强制走网络',async()=>{
    const pick=vi.fn()
    mock.mockImplementation(async path=>{
      if(path==='/v1/workspaces')return { defaultWorkspaceId: 'personal', workspaces: [{id:'personal',name:'个人库'},{id:'other',name:'其他空间'},{id:'w',name:'项目纪要'}] }
      if(path.endsWith('/projects/child'))return {effectiveWorkspaces:[{id:null,accessible:false},{id:'w',accessible:true}]}
      return {nodes:[{id:'d',kind:1,currentRevisionId:'r1',name:'周会',hasChildren:false},{id:'empty',kind:1,name:'空文件',currentRevisionId:null,hasChildren:false}]}
    })
    const root=mount(()=>h(TaskDocPicker,{projectId:child,onPick:pick}));await flush()
    expect(root.textContent).toContain('个人库')
    expect(root.querySelector('select')!.value).toBe('w')
    expect(root.querySelectorAll('li button')).toHaveLength(1)
    button(root,'关联').click()
    expect(pick).toHaveBeenCalledWith({workspaceId:'w',nodeId:'d',name:'周会'})
    expect(mock.mock.calls.every(([,options])=>(options as {networkOnly?:boolean})?.networkOnly===true)).toBe(true)
  })

it('结项详情保留结项快照，解除受限引用和添加 Git、环境发布结果在同一命令生效',async()=>{
    const closed={...full(),status:'canceled' as const,closedAt:'2026-11-15T02:00:00Z',closedBy:me,closedChannel:'mcp',cancelReason:'需求撤销',latestProgress:'已说明原因',
      references:[{kind:'document' as const,accessible:false,referenceId:'hidden',label:'受限文档'}]}
    vi.mocked(raw).mockResolvedValueOnce(new Response(JSON.stringify({
      nodes: [{id:parent,name:'父',parentId:null},{id:child,name:'结算组',parentId:parent}],
    })))
    mock.mockImplementation(async(path,init)=>{
      if(init?.method==='PATCH')return {projectId:child,taskId:'t1'}
      if(path.includes('assignee-filter'))return {items:[],nextCursor:null}
      if(path.endsWith('/events'))return {items:[],nextBeforeVersion:null}
      if(path.endsWith('/t1'))return closed
      if(path.endsWith('/v/results'))return {items:[{kind:'result',resultId:'rr',environment:'prod',outcome:'succeeded',occurredAt:closed.closedAt}],nextCursor:null}
      if(path.includes('software-releases'))return {items:[{projectId:child,releaseId:'v',component:'票务',version:'2.0'}],nextCursor:null}
      return {...dateInfo,items:[closed]}
    })
    const root=mount(()=>h(TaskPanel,{scope:parent,meId:me,writableProjects:members,overlayOnly:true,detail:{projectId:child,taskId:'t1'}}))
    await flush();expect(root.textContent).not.toContain('看板');expect(root.textContent).toContain('需求撤销')
    expect(root.textContent).toContain('受限文档');expect(root.textContent).not.toContain('编辑任务')
    button(root,'维护关联').click();await flush()
    const form=root.querySelector('form')!
    button(form,'解除').click();button(form,'+ Git').click();await flush()
    change(form,'.git-fields input[name=repositoryUrl]','git@gitlab.example.test:owner/other.git')
    const sha='ac'.repeat(20);const inputs=form.querySelectorAll<HTMLInputElement>('.git-fields input')
    inputs[1]!.value=sha;inputs[1]!.dispatchEvent(new Event('input',{bubbles:true}))
    button(form,'添加代码关联').click();button(form,'+ 发布').click();await flush()
    change(form,'.release-picker label:nth-of-type(2) select','v','change');await flush()
    change(form,'.release-picker label:nth-of-type(3) select','rr','change');button(form,'添加发布关联').click();await flush()
    submit(root);await flush()
    expect(payload(0)).toMatchObject({kind:'references',references:{remove:['hidden'],add:[
      {kind:'git',repositoryUrl:'https://gitlab.example.test/owner/other',commit:sha},
      {kind:'release',releaseId:'v',resultId:'rr'}]}})
    expect(payload(0)).not.toHaveProperty('to');expect(root.textContent).toContain('需求撤销')
    expect(root.textContent).toContain('已说明原因')
  })
  it('甘特用真实日期渲染双端延续、单日条和仅截止点',async()=>{
    const root=mount(()=>h(TaskGanttView,{unit:'week',from:'2026-11-16',to:'2026-11-22',total:20,
      rows:[base,{...base,taskId:'span',plannedStartDate:'2026-11-14',dueDate:'2026-11-25'},
        {...base,taskId:'same',plannedStartDate:base.dueDate}]}))
    expect(root.querySelectorAll('.point')).toHaveLength(1)
    expect(root.querySelectorAll('.left,.right')).toHaveLength(2)
    const tracks=root.querySelectorAll<HTMLElement>('.track')
    expect(Number.parseFloat(tracks[1]!.style.getPropertyValue('--width'))).toBe(100)
    expect(Number.parseFloat(tracks[2]!.style.getPropertyValue('--width'))).toBeCloseTo(100/7)
    expect(root.textContent).toContain('20 项')
    expect(windowFor('2024-03-31','month',-1)).toEqual({from:'2024-02-01',to:'2024-02-29'})
  })

  it('TV2-3: 自定义列显隐、排序、锁列、恢复默认并按 meId 隔离重新拉取偏好', async () => {
    const meId = ref('user-a')
    const defaultCols = [
      { key: 'title', visible: true, locked: true },
      { key: 'latestProgress', visible: true, locked: false },
      { key: 'tags', visible: true, locked: false },
      { key: 'project', visible: true, locked: false },
      { key: 'status', visible: true, locked: false },
      { key: 'assignee', visible: true, locked: false },
      { key: 'plannedStartDate', visible: true, locked: false },
      { key: 'dueDate', visible: true, locked: false },
      { key: 'createdAt', visible: false, locked: false },
      { key: 'updatedAt', visible: false, locked: false },
    ]
    const savedPrefs: Record<string, { columns: { key: string; visible: boolean; locked: boolean }[]; pageSize: number; updatedAt: string | null }> = {
      'user-a': {
        columns: defaultCols.map(c => ({ ...c })),
        pageSize: 20,
        updatedAt: null,
      },
      'user-b': {
        columns: [
          { key: 'title', visible: true, locked: true },
          { key: 'latestProgress', visible: false, locked: false },
          { key: 'tags', visible: false, locked: false },
          { key: 'project', visible: true, locked: false },
          { key: 'status', visible: true, locked: false },
          { key: 'assignee', visible: true, locked: false },
          { key: 'plannedStartDate', visible: false, locked: false },
          { key: 'dueDate', visible: true, locked: false },
          { key: 'createdAt', visible: true, locked: false },
          { key: 'updatedAt', visible: false, locked: false },
        ],
        pageSize: 50,
        updatedAt: '2026-11-19T01:00:00Z',
      },
    }
    const rowWithMeta: Row = {
      ...base,
      createdAt: '2026-11-10T02:00:00Z',
      tags: ['性能', '限流'],
      attachmentCount: 2,
      latestProgress: '已完成压测验证',
    }
    mock.mockImplementation(async (path, init) => {
      if (path === '/v1/preferences/tasks-list') {
        expect((init as { networkOnly?: boolean })?.networkOnly).toBe(true)
        if (init?.method === 'PUT') {
          const body = JSON.parse(String(init.body))
          if (body.reset) {
            const reset = {
              columns: defaultCols.map(c => ({ ...c })),
              pageSize: 20,
              updatedAt: null,
            }
            savedPrefs[meId.value] = reset
            return reset
          }
          const next = {
            columns: body.columns.map((c: { key: string; visible: boolean }) => ({
              ...c,
              locked: c.key === 'title',
            })),
            pageSize: body.pageSize ?? 20,
            updatedAt: '2026-11-19T03:00:00Z',
          }
          savedPrefs[meId.value] = next
          return next
        }
        return savedPrefs[meId.value]!
      }
      if (path.includes('assignee-filter')) return { items: [], nextCursor: null }
      return { ...dateInfo, items: [rowWithMeta], totalCount: 1, page: 1, pageSize: savedPrefs[meId.value]!.pageSize, totalPages: 1 }
    })

    const root = mount(() => h(TaskPanel, { scope: parent, meId: meId.value, writableProjects: members }))
    await flush()
    expect(root.textContent).toContain('# 性能')
    expect(root.textContent).toContain('# 限流')
    expect(root.textContent).toContain('已完成压测验证')
    expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).toEqual([
      '任务名称与最新进展', '所属项目', '状态', '负责人', '计划开始', '截止日期', '工作量',
    ])

    // Open column popover, verify title is locked, toggle plannedStartDate off and createdAt on
    button(root, '列设置').click()
    await flush()
    const checkboxes = Array.from(root.querySelectorAll<HTMLInputElement>('.columns-panel input[type=checkbox]'))
    expect(checkboxes[0]!.disabled).toBe(true)
    expect(checkboxes[0]!.checked).toBe(true)

    const toggleByLabel = (label: string) => {
      const row = Array.from(root.querySelectorAll('.column-row')).find(el => el.textContent?.includes(label))!
      const input = row.querySelector<HTMLInputElement>('input[type=checkbox]')!
      input.checked = !input.checked
      input.dispatchEvent(new Event('change', { bubbles: true }))
    }
    toggleByLabel('计划开始')
    await flush()
    toggleByLabel('创建时间')
    await flush()
    root.querySelector<HTMLButtonElement>('[aria-label="上移状态"]')!.click()
    await flush()

    expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).toEqual([
      '任务名称与最新进展', '状态', '所属项目', '负责人', '截止日期', '创建时间', '工作量',
    ])

    // Wait for debounced PUT save
    await new Promise(resolve => setTimeout(resolve, 260))
    await flush()
    const puts = mock.mock.calls.filter(([p, init]) => p === '/v1/preferences/tasks-list' && init?.method === 'PUT')
    expect(puts.length).toBeGreaterThanOrEqual(1)
    const lastPutBody = JSON.parse(String(puts[puts.length - 1]![1]!.body))
    expect(lastPutBody.columns.find((c: { key: string }) => c.key === 'plannedStartDate').visible).toBe(false)
    expect(lastPutBody.columns.find((c: { key: string }) => c.key === 'createdAt').visible).toBe(true)

    // Reset to default
    button(root, '恢复默认').click()
    await flush()
    const resetCall = mock.mock.calls.find(([p, init]) => p === '/v1/preferences/tasks-list' && init?.method === 'PUT' && String(init.body).includes('"reset":true'))
    expect(resetCall).toBeTruthy()
    expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).toEqual([
      '任务名称与最新进展', '所属项目', '状态', '负责人', '计划开始', '截止日期', '工作量',
    ])

    // Switch account meId -> immediately resets and re-fetches user-b preferences with networkOnly: true
    meId.value = 'user-b'
    await flush()
    await vi.waitFor(() => {
      expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).toEqual([
        '任务名称', '所属项目', '状态', '负责人', '截止日期', '创建时间', '工作量',
      ])
    })
    expect(root.textContent).not.toContain('# 性能')
    expect(root.textContent).not.toContain('已完成压测验证')
    expect(mock.mock.calls.some(([path]) => path.includes('pageSize=50'))).toBe(true)
  })

  it('TV2-3: 标准页码分页、切每页条数保存偏好、越界回退无二次请求、筛选重置回第 1 页与多标签筛选', async () => {
    let listFetches = 0
    mock.mockImplementation(async (path, init) => {
      const url = new URL(path, 'http://test')
      if (url.pathname.endsWith('/preferences/tasks-list')) {
        if (init?.method === 'PUT') {
          const body = JSON.parse(String(init.body))
          return {
            columns: body.columns.map((c: { key: string; visible: boolean }) => ({ ...c, locked: c.key === 'title' })),
            pageSize: body.pageSize ?? 20,
            updatedAt: '2026-11-19T04:00:00Z',
          }
        }
        return { columns: [], pageSize: 20, updatedAt: null }
      }
      if (url.pathname.endsWith('assignee-filter')) return { items: [], nextCursor: null }
      if (url.pathname.endsWith('/tasks/tags')) {
        return { items: [{ tag: '性能', count: 5 }, { tag: '安全', count: 3 }] }
      }
      listFetches++
      const requestedPage = Number(url.searchParams.get('page') ?? '1')
      const requestedSize = Number(url.searchParams.get('pageSize') ?? '20')
      const totalCount = url.searchParams.get('tags') ? 6 : 48
      const totalPages = Math.max(1, Math.ceil(totalCount / requestedSize))
      // Simulate server single-snapshot rollback when page 3 is clamped to 2
      const effectivePage = requestedPage === 3 ? 2 : Math.min(requestedPage, totalPages)
      return {
        ...dateInfo,
        presentation: 'list',
        items: [{ ...base, taskId: `t-p${effectivePage}`, title: `第${effectivePage}页任务` }],
        totalCount,
        page: effectivePage,
        pageSize: requestedSize,
        totalPages,
      }
    })

    const root = mount(() => h(TaskPanel, { scope: parent, meId: me, writableProjects: members }))
    await flush()
    expect(root.textContent).toContain('共 48 项 · 第 1–20 项')
    expect(mock.mock.calls.some(([p]) => p.includes('page=1') && p.includes('pageSize=20') && !p.includes('cursor='))).toBe(true)

    // Go to page 2
    button(root, '2').click()
    await flush()
    expect(root.textContent).toContain('共 48 项 · 第 21–40 项')
    expect(root.textContent).toContain('第2页任务')

    // Go to page 3 -> server rolls back to page 2 without a second list fetch
    const beforeRollback = listFetches
    button(root, '3').click()
    await flush()
    expect(listFetches).toBe(beforeRollback + 1)
    expect(root.querySelector('.page-btn.active')?.textContent?.trim()).toBe('2')

    // Filter by two tags -> resets back to page 1 and passes tags=性能,安全
    button(root, '筛选').click()
    await flush()
    Array.from(root.querySelectorAll<HTMLButtonElement>('.tag-option-btn')).find(b => b.textContent?.includes('性能'))!.click()
    await flush()
    Array.from(root.querySelectorAll<HTMLButtonElement>('.tag-option-btn')).find(b => b.textContent?.includes('安全'))!.click()
    await flush()
    button(root, '应用筛选').click()
    await flush()
    const lastTaskCall = mock.mock.calls.filter(([p]) => p.startsWith('/v1/projects/parent/tasks?')).pop()![0]
    const lastUrl = new URL(lastTaskCall, 'http://test')
    expect(lastUrl.searchParams.get('page')).toBe('1')
    expect(lastUrl.searchParams.get('tags')).toBe('性能,安全')
    expect(root.textContent).toContain('共 6 项 · 第 1–6 项')

    // Change page size to 50 -> resets to page 1 and persists preference
    const sizeSelect = root.querySelector<HTMLSelectElement>('select[aria-label="每页条数"]')!
    sizeSelect.value = '50'
    sizeSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    expect(mock.mock.calls.some(([p, init]) => p === '/v1/preferences/tasks-list' && init?.method === 'PUT' && String(init.body).includes('"pageSize":50'))).toBe(true)
    expect(mock.mock.calls.some(([p]) => p.includes('page=1') && p.includes('pageSize=50'))).toBe(true)
  })

  it('TV2-3: 命中同账号偏好缓存时不触发重复列表请求，切号时仍严格隔离不串号', async () => {
    const cachedPrefs = {
      columns: defaultTaskListPreferences().columns.map(col =>
        col.key === 'createdAt' ? { ...col, visible: true } : col,
      ),
      pageSize: 50 as const,
      updatedAt: '2026-11-19T03:00:00Z',
    }
    setCachedTaskListPreferences(me, cachedPrefs)

    const meId = ref(me)
    let listFetches = 0
    mock.mockImplementation(async path => {
      if (path === '/v1/preferences/tasks-list') {
        if (meId.value === me) return cachedPrefs
        return { columns: [], pageSize: 20, updatedAt: null }
      }
      if (path.includes('assignee-filter')) return { items: [], nextCursor: null }
      listFetches++
      const url = new URL(path, 'http://test')
      const size = Number(url.searchParams.get('pageSize') ?? '20')
      return { ...dateInfo, presentation: 'list', items: [base], totalCount: 1, page: 1, pageSize: size, totalPages: 1 }
    })

    const root = mount(() => h(TaskPanel, { scope: parent, meId: meId.value, writableProjects: members }))
    await flush()

    // Warm preference cache -> only ONE initial list fetch, already using pageSize=50 and cached columns
    expect(listFetches).toBe(1)
    const firstListCall = mock.mock.calls.find(([p]) => p.startsWith('/v1/projects/parent/tasks?'))![0]
    expect(firstListCall).toContain('pageSize=50')
    expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).toContain('创建时间')
    expect(
      mock.mock.calls.some(
        ([p, opts]) => p === '/v1/preferences/tasks-list' && (opts as { networkOnly?: boolean })?.networkOnly === true,
      ),
    ).toBe(true)

    // Switch to another user without cached preferences -> resets immediately to defaults (pageSize=20, no 创建时间)
    meId.value = 'user-other'
    await flush()
    const secondListCall = mock.mock.calls.filter(([p]) => p.startsWith('/v1/projects/parent/tasks?')).pop()![0]
    expect(secondListCall).toContain('pageSize=20')
    expect(Array.from(root.querySelectorAll('thead th')).map(th => th.textContent?.trim())).not.toContain('创建时间')
  })

  it('normalizeGitRepositoryUrl 将标准 SSH 与带 .git 后缀地址规范化为 HTTPS 仓库地址', () => {
    expect(normalizeGitRepositoryUrl('git@gitlab.example.test:owner/other.git')).toBe(
      'https://gitlab.example.test/owner/other',
    )
    expect(normalizeGitRepositoryUrl('git@GITLAB.EXAMPLE.TEST:owner/project.GIT/')).toBe(
      'https://gitlab.example.test/owner/project',
    )
    expect(normalizeGitRepositoryUrl('ssh://git@gitlab.example.test:2222/owner/project.git')).toBe(
      'https://gitlab.example.test/owner/project',
    )
    expect(normalizeGitRepositoryUrl('https://gitlab.example.test/owner/project.git/')).toBe(
      'https://gitlab.example.test/owner/project',
    )
    expect(normalizeGitRepositoryUrl('token@gitlab.example.test:owner/project.git')).toBe(
      'token@gitlab.example.test:owner/project.git',
    )
  })

  it('gitReferenceExternalUrl 生成兼容 GitLab 10.8 与新版 GitLab/GitHub 的 commit 与 blob 链接', () => {
    const sha = '8bd695c70b4a1d85ba82a27a73bec1ac1a89c4f2'
    expect(
      gitReferenceExternalUrl({
        referenceId: 'r1',
        kind: 'git',
        accessible: true,
        repositoryUrl: 'https://gitlab.example.test/owner/other',
        commit: sha,
      }),
    ).toBe(`https://gitlab.example.test/owner/other/commit/${sha}`)
    expect(
      gitReferenceExternalUrl({
        referenceId: 'r2',
        kind: 'git',
        accessible: true,
        repositoryUrl: 'https://gitlab.example.test/owner/project',
        commit: sha,
        path: 'web/src/tasks/TaskDetailDialog.vue',
        lineStart: 12,
        lineEnd: 20,
      }),
    ).toBe(`https://gitlab.example.test/owner/project/blob/${sha}/web/src/tasks/TaskDetailDialog.vue#L12-20`)
    expect(
      gitReferenceExternalUrl({
        referenceId: 'r3',
        kind: 'git',
        accessible: true,
        repositoryUrl: 'https://github.com/org/repo',
        commit: sha,
        path: 'src/app.ts',
        lineStart: 5,
        lineEnd: 9,
      }),
    ).toBe(`https://github.com/org/repo/blob/${sha}/src/app.ts#L5-L9`)
    expect(
      gitReferenceExternalUrl({
        referenceId: 'r4',
        kind: 'git',
        accessible: true,
        repositoryUrl: 'https://gitlab.example.test/owner/project',
        commit: sha,
        permalink: `https://gitlab.example.test/owner/project/commit/${sha}`,
      }),
    ).toBe(`https://gitlab.example.test/owner/project/commit/${sha}`)
    expect(
      gitReferenceExternalUrl({
        referenceId: 'r5',
        kind: 'git',
        accessible: true,
        repositoryUrl: 'http://gitlab.example.test/owner/project',
        commit: sha,
      }),
    ).toBeUndefined()
  })

  it('opens the shared attachment preview inside the TaskPanel detail overlay', async () => {
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:panel-image')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const withAttachment: Detail = {
      ...full(),
      attachmentCount: 1,
      attachments: [{
        attachmentId: 'a1',
        projectId: child,
        fileName: 'shot.png',
        contentType: 'image/png',
        sizeBytes: 1024,
        sha256: 'a'.repeat(64),
        previewable: true,
        previewKind: 'image',
        contentPath: '/v1/projects/child/tasks/attachments/a1/content',
        previewPath: null,
        uploadedAt: '2026-11-18T02:00:00Z',
      }],
    }
    mock.mockImplementation(async path => {
      if (path.endsWith('/events')) return { items: [], nextBeforeVersion: null }
      if (path.includes('assignee-filter')) return { items: [], nextCursor: null }
      if (path.endsWith('/t1')) return withAttachment
      return { ...dateInfo, items: [base] }
    })
    mockRaw.mockResolvedValue(new Response(new Uint8Array([1, 2, 3]), {
      status: 200,
      headers: { 'Content-Type': 'image/png' },
    }))
    const root = mount(() => h(TaskPanel, {
      scope: parent, meId: me, writableProjects: members, overlayOnly: true,
      detail: { projectId: child, taskId: 't1' },
    }))
    await flush()
    button(root, 'shot.png').click()
    await flush()
    expect(root.querySelector('[role="tablist"]')).not.toBeNull()
    await vi.waitFor(() => {
      expect(root.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:panel-image')
    })
  })
})
