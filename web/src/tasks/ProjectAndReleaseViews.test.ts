import { createApp,defineComponent,h,nextTick,ref,type App } from 'vue'
import { afterEach,beforeEach,describe,expect,it,vi } from 'vitest'
import { api, ApiError } from '../api'
import ProjectFormDialog from './ProjectFormDialog.vue'
import type { ProjectNode } from './projectUi'
import ReleaseLedgerView from './ReleaseLedgerView.vue'
import ReleaseFormDialog from './ReleaseFormDialog.vue'
import type { ReleaseDetail,ReleaseEntry,ReleaseKey } from './releaseUi'
vi.mock('../api',async original=>({...await original<typeof import('../api')>(),api:vi.fn()}))
vi.mock('../dialog',()=>({confirmAction:vi.fn(async()=>true)}))
const desktop = vi.hoisted(() => ({ isDesktopShell: vi.fn(() => false), sessionStatus: vi.fn() }))
vi.mock('../platform', async original => ({ ...await original<typeof import('../platform')>(), isDesktopShell: desktop.isDesktopShell }))
vi.mock('../desktop/session', async original => ({ ...await original<typeof import('../desktop/session')>(), sessionStatus: desktop.sessionStatus }))
vi.mock('vue-router',async original=>({...await original<typeof import('vue-router')>(),useRouter:()=>({push:vi.fn()})}))
vi.mock('element-plus',async importOriginal=>{
  const actual = await importOriginal<typeof import('element-plus')>()
  const {defineComponent,h}=await import('vue')
  return {
    ...actual,
    ElDialog:defineComponent({inheritAttrs:false,props:['title','beforeClose'],setup(p,{slots}){return ()=>h('section',{role:'dialog','aria-label':p.title},[h('button',{type:'button',class:'el-dialog__headerbtn','aria-label':'Close',onClick:()=>p.beforeClose?.(()=>{})}),slots.default?.(),slots.footer?.()])}}),
  }
})
const mock=vi.mocked(api),apps:App[]=[]
function mount(render:()=>ReturnType<typeof h>){const root=document.createElement('div');document.body.append(root);const app=createApp(defineComponent({setup:()=>render}));app.mount(root);apps.push(app);return root}
function button(root:HTMLElement,text:string){const b=[...root.querySelectorAll('button')].find(x=>x.textContent?.trim()===text);if(!b)throw Error('缺少 '+text+' '+root.textContent);return b}
function change(input:HTMLInputElement|HTMLSelectElement|HTMLTextAreaElement,value:string,kind='input'){input.value=value;input.dispatchEvent(new Event(kind,{bubbles:true}))}
function submit(root:HTMLElement){root.querySelector('form')!.dispatchEvent(new Event('submit',{bubbles:true,cancelable:true}))}
async function flush(){for(let i=0;i<4;i++){await Promise.resolve();await nextTick()}}
const release:ReleaseDetail={projectId:'p',projectName:'研发子项目',releaseId:'v',component:'票务',version:'v2',
  siteRestricted:true,registeredAt:'2026-11-18T01:00:00Z',registeredBy:'agent',channel:'mcp',webUrl:'/tasks/p/releases/v',latestResults:[],linkedTasks:[],totalLinkedTasks:0,nextTaskCursor:null}
const item:ReleaseEntry={projectId:'p',releaseId:'v',entryId:'r',resultId:'r',kind:'result',seq:1,actorId:'u',channel:'mcp',
  recordedAt:'2026-11-18T03:00:00Z',occurredAt:'2026-11-18T02:00:00Z',environment:'production',action:'deploy',outcome:'failed',
  isVoided:false,isSuperseded:false,webUrl:'/tasks/p/releases/v?result=r'}
beforeEach(()=>{mock.mockReset()})
afterEach(()=>{for(const app of apps.splice(0))app.unmount();document.body.replaceChildren()})
describe('项目与软件台账',()=>{

  it('discards an in-flight ledger page from the previous scope while hidden', async () => {
    const scope = ref('old'), hidden = ref(false)
    let finish: ((value: unknown) => void) | undefined
    mock.mockImplementation(path => path.startsWith('/v1/projects/old/') ? new Promise(resolve => { finish = resolve })
      : Promise.resolve({ items: [{ ...release, component: '新组件' }], nextCursor: null }))
    const root = mount(() => h(ReleaseLedgerView, { scope: scope.value, writableProjects: [], overlayOnly: hidden.value }))
    await flush()
    hidden.value = true
    scope.value = 'new'
    await flush()
    finish?.({ items: [release], nextCursor: null })
    await flush()
    hidden.value = false
    await flush()
    expect(root.textContent).not.toContain(release.component)
    expect(root.textContent).toContain('新组件')
  })

  it('keeps paginated release rows across focus and pauses the hidden ledger', async () => {
    const hidden = ref(false)
    mock.mockImplementation(async path => ({
      items: [path.includes('cursor=next') ? { ...release, releaseId: 'v3', version: 'v3' } : release],
      nextCursor: path.includes('cursor=next') ? null : 'next'
    }))
    const root = mount(() => h(ReleaseLedgerView, { scope: 'parent', writableProjects: [], overlayOnly: hidden.value }))
    await flush()
    button(root, '加载更多版本').click()
    await flush()
    window.dispatchEvent(new Event('focus'))
    expect(root.textContent).toContain('票务 · v2')
    expect(root.textContent).toContain('票务 · v3')
    hidden.value = true
    await flush()
    window.dispatchEvent(new Event('online'))
    await flush()
    expect(mock).toHaveBeenCalledTimes(2)
    hidden.value = false
    await flush()
    expect(root.textContent).toContain('票务 · v3')
  })

  it('台账弹窗保留父节点，版本反查和指定结果走对象所属子项目，并能关闭回到筛选',async()=>{
    const active=ref<ReleaseKey|null>(null),toTask=vi.fn()
    mock.mockImplementation(async path=>{
      if(path.endsWith('/results/r'))return item
      if(path.includes('/results'))return {items:[item],nextCursor:null}
      if(path.endsWith('/v'))return {...release,latestResults:[item],totalLinkedTasks:1,linkedTasks:[{projectId:'p',taskId:'t',projectName:'交付',title:'核对',status:'done',linksWholeRelease:false,resultIds:['r']}]}
      return {items:[release],nextCursor:null}
    })
    const root=mount(()=>h(ReleaseLedgerView,{scope:'parent',writableProjects:[],detail:active.value,onOpenRelease:(p:string,v:string)=>{active.value={projectId:p,releaseId:v,resultId:'r'}},onCloseRelease:()=>{active.value=null},onOpenTask:toTask}))
    await flush();change(root.querySelector<HTMLInputElement>('input[type=search]')!,'票务');submit(root);await flush()
    button(root,'票务 · v2').click();await flush()
    expect(active.value?.projectId).toBe('p');expect(root.textContent).toContain('链接指向的发布记录')
    expect(root.textContent).toContain('关联站点受限');expect(root.textContent).not.toContain('登记发布结果')
    expect(root.textContent).toContain('实际发生');expect(root.textContent).toContain('登记 ·')
    button(root,'核对').click();expect(toTask).toHaveBeenCalledWith('p','t')
    const dialog=root.querySelector<HTMLElement>('[role=dialog]')!
    expect([...dialog.querySelectorAll('button')].some(b=>b.textContent?.trim()==='关闭')).toBe(false)
    dialog.querySelector<HTMLButtonElement>('.el-dialog__headerbtn')!.click();await flush();expect(root.querySelector<HTMLInputElement>('input[type=search]')!.value).toBe('票务')
  })

  it('版本作废需要原因，登记发布结果传上海实际时间与稳定作业标识',async()=>{
    const projects=[{id:'p',name:'交易'}]
    mock.mockResolvedValue({projectId:'p',releaseId:'v'})
    const recordRoot=mount(()=>h(ReleaseFormDialog,{scope:'p',mode:'record',release,projects}));await flush()
    change(recordRoot.querySelector<HTMLInputElement>('input[placeholder="例如 production"]')!,'prod')
    change(recordRoot.querySelector<HTMLInputElement>('input[type=datetime-local]')!,'2026-11-18T14:20')
    change(recordRoot.querySelector<HTMLInputElement>('input[placeholder="同一次作业使用同一标识"]')!,'ci-208');submit(recordRoot);await flush()
    const record=mock.mock.calls[0]!
    expect(record[0]).toBe('/v1/projects/p/software-releases/v/results')
    expect(JSON.parse(record[1]!.body as string)).toMatchObject({environment:'prod',occurredAt:'2026-11-18T14:20:00+08:00',attemptKey:'ci-208'})
    const voidRoot=mount(()=>h(ReleaseFormDialog,{scope:'p',mode:'void-release',release,projects}));await flush();submit(voidRoot);await flush()
    expect(voidRoot.textContent).toContain('请填写作废原因');expect(mock.mock.calls).toHaveLength(1)
    change(voidRoot.querySelector('textarea')!,'误建空版本');submit(voidRoot);await flush()
    expect(mock.mock.calls[1]![0]).toBe('/v1/projects/p/software-releases/v/void')
    expect(JSON.parse(mock.mock.calls[1]![1]!.body as string).reason).toBe('误建空版本')
  })
  it('发布结果更正继承环境与发生时间；丢响应后保留命令键',async()=>{
    let count=0
    mock.mockImplementation(async()=>{if(++count===1)throw new TypeError('disconnected');return {releaseId:'v',resultId:'r2',projectId:'p'}})
    const saved=vi.fn(),root=mount(()=>h(ReleaseFormDialog,{mode:'correct',scope:'p',projects:[{id:'p',name:'研发'}],release,entry:item,onSaved:saved}))
    await flush();change(root.querySelectorAll('select')[1]!,'succeeded','change');change(root.querySelectorAll('textarea')[1]!,'更正误报');submit(root);await flush()
    button(root,'重试原请求').click();await flush()
    const first=mock.mock.calls[0]!,second=mock.mock.calls[1]!
    expect(first[0]).toBe('/v1/projects/p/software-releases/v/results/r/correct')
    expect(first[1]!.body).toEqual(second[1]!.body)
    const body=JSON.parse(first[1]!.body as string)
    expect(body).toMatchObject({outcome:'succeeded',action:'deploy',correctionReason:'更正误报'})
    expect(body.environment).toBeUndefined();expect(body.occurredAt).toBeUndefined();expect(saved).toHaveBeenCalledTimes(1)
  })

})


describe('Project editor hydration and command replay', () => {
  const current = { id: 'p', name: 'Original', description: 'Existing draft', etag: '"p1"' } as ProjectNode
  const choices = { workspaces: [{ id: 'w', name: 'Notes' }], sites: [{ id: 's', name: 'Site' }],
    inheritedWorkspaceIds: [], inheritedSiteIds: [] }

  it.each(['create', 'edit'] as const)('locks %s until both requests hydrate', async mode => {
    let finishChoices!: (value: typeof choices) => void
    let finishProject!: (value: ProjectNode) => void
    mock.mockImplementation(path => path.startsWith('/v1/projects/linkable-resources')
      ? new Promise(resolve => { finishChoices = resolve })
      : new Promise(resolve => { finishProject = resolve }))
    const closed = vi.fn()
    const root = mount(() => h(ProjectFormDialog, { mode, project: mode === 'edit' ? current : undefined,
      meId: 'owner', onClose: closed }))
    const name = root.querySelector<HTMLInputElement>('[data-field=name]')!
    const description = root.querySelector<HTMLTextAreaElement>('[data-field=description]')!
    expect(name.disabled).toBe(true)
    expect(description.disabled).toBe(true)
    expect(button(root, '取消').disabled).toBe(false)
    finishChoices(choices)
    await flush()
    if (mode === 'edit') {
      expect(name.disabled).toBe(true)
      finishProject(current)
      await flush()
    }
    expect(name.disabled).toBe(false)
    expect(name.value).toBe(mode === 'edit' ? current.name : '')
    expect(description.disabled).toBe(false)
    expect(root.querySelector<HTMLFieldSetElement>('[data-field=sites]')!.disabled).toBe(false)
    expect(root.querySelector<HTMLFieldSetElement>('[data-field=workspaces]')!.disabled).toBe(false)
  })

  it.each([new TypeError('Connection lost'), new ApiError(503, 'Unavailable')])(
    'locks visible values and sends an identical request after %s', async failure => {
      const writes: string[] = []
      let rejectWrite!: (error: Error) => void
      mock.mockImplementation(async (path, init) => {
        if (path.startsWith('/v1/projects/linkable-resources')) return choices
        writes.push(String(init?.body))
        if (writes.length === 1) return new Promise((_resolve, reject) => { rejectWrite = reject })
        return { projectId: 'p' }
      })
      const closed = vi.fn()
      const root = mount(() => h(ProjectFormDialog, { mode: 'create', meId: 'owner', onClose: closed }))
      await flush()
      const name = root.querySelector<HTMLInputElement>('[data-field=name]')!
      change(name, 'Frozen project')
      submit(root)
      await flush()
      expect(name.disabled).toBe(true)
      rejectWrite(failure)
      await flush()
      expect(name.value).toBe('Frozen project')
      expect(name.disabled).toBe(true)
      expect(root.querySelector<HTMLFieldSetElement>('[data-field=sites]')!.disabled).toBe(true)
      expect(root.querySelector<HTMLFieldSetElement>('[data-field=workspaces]')!.disabled).toBe(true)
      expect(button(root, '取消').disabled).toBe(false)
      expect(button(root, '按原请求重试').disabled).toBe(false)
      submit(root)
      await flush()
      expect(writes).toHaveLength(2)
      expect(writes[1]).toBe(writes[0])
      expect(JSON.parse(writes[0]!)).toMatchObject({ clientRequestId: expect.any(String), name: 'Frozen project' })
      expect(closed).toHaveBeenCalledOnce()
    },
  )

  it('blocks further saves on a version conflict', async () => {
    mock.mockImplementation(async (path, init) => {
      if (path.startsWith('/v1/projects/linkable-resources')) return choices
      if (init?.method === 'PATCH') throw new ApiError(412, 'Conflict')
      return current
    })
    const root = mount(() => h(ProjectFormDialog, { mode: 'edit', project: current, meId: 'owner' }))
    await flush()
    const name = root.querySelector<HTMLInputElement>('[data-field=name]')!
    change(name, 'Draft')
    submit(root)
    await flush()
    expect(name.disabled).toBe(true)
    expect(name.value).toBe('Draft')
    expect(button(root, '保存').disabled).toBe(true)
    expect(button(root, '取消').disabled).toBe(false)
    submit(root)
    expect(mock.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1)
  })

  it('keeps ReleaseFormDialog submit enabled on create with writable projects and jumps back to projectId from site tab', async () => {
    const root = mount(() => h(ReleaseFormDialog, {
      mode: 'create',
      scope: 'all',
      projects: [{ id: 'p1', name: '项目一' }, { id: 'p2', name: '项目二' }],
    }))
    await flush()
    const tabs = [...root.querySelectorAll<HTMLButtonElement>('[role="tab"]')]
    expect(tabs[0].classList.contains('active')).toBe(true)
    tabs[1].click()
    await flush()
    expect(tabs[1].classList.contains('active')).toBe(true)
    expect(button(root, '登记版本').disabled).toBe(false)
    submit(root)
    await flush()
    expect(tabs[0].classList.contains('active')).toBe(true)
    expect(root.querySelector('[data-field="projectId"]')?.closest('[data-form-tab="basic"]')).not.toBeNull()
  })
})
