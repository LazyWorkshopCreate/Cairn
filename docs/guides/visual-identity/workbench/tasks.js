// 进度、需求和发布日期共享一组任务。示例日历固定在 2026 年 12 月。
const phases = ['待办', '进行中', '已完成']
const taskPages = [['tasks', '任务'], ['needs', '需求'], ['releases', '软件发布'], ['metrics', '统计分析']]
const displays = [['list', '列表', 'list'], ['board', '看板', 'board'], ['gantt', '甘特图', 'gantt']]
const projectTasks = () => db.tasks.filter(task => task.project === s.project)
const projectNeeds = () => db.needs.filter(need => need.project === s.project)
const taskCount = id => db.tasks.filter(t => t.project === id).length
const pointSum = list => list.reduce((sum, task) => sum + Number(task.points), 0)
const formatDate = date => date ? date.slice(5).replace('-', ' 月 ') + ' 日' : '未排期'
const isFiltered = () => s.phase !== -1 || !!s.tag || !!s.need
const phaseMark = phase => `<span class="phase-mark state-${phase}" aria-hidden="true">${phase === 2 ? icon('check', 13) : ''}</span>`
const phaseLabel = phase => `<span class="phase-label">${phaseMark(phase)}${phases[phase]}</span>`

function filteredTasks() {
  return projectTasks().filter(task => (s.phase === -1 || task.phase === s.phase)
    && (!s.tag || task.tag === s.tag) && (!s.need || task.need === s.need)
    && matchText(task.title, s.taskQuery))
}
function clearTaskFilters() {
  Object.assign(s, { phase: -1, tag: '', need: 0, taskQuery: '' })
}
function projectTree(parent = 0, depth = 0) {
  return db.projects.filter(item => item.parent === parent).map(item =>
    btn(`${icon('folder', 17)}<span class="truncate">${esc(item.name)}</span><small>${taskCount(item.id)}</small>`,
      'project:' + item.id, 'context-row', item.name,
      `style="padding-left:${Math.min(10 + depth * 16, 60)}px" ${selected(s.project === item.id)}`)
    + projectTree(item.id, depth + 1)).join('')
}

function tasksSide() {
  const heading = `<div class="side-heading"><h2>项目</h2>${tool('add', '新建项目', 'newProject', 'dense')}</div>`
  const links = [
    ['knowledge', '山野手记', 'space:1'],
    ...db.sites.filter(site => site.project === s.project).map(site => ['sites', site.title, 'site:' + site.id])
  ]
  return heading + `<div class="side-scroll" data-keep="project-tree">${projectTree()}
    <h3 class="side-label">任务状态</h3>${phases.map((label, i) => btn(
      `${phaseMark(i)}<span>${label}</span><small>${projectTasks().filter(t => t.phase === i).length}</small>`,
      'byPhase:' + i, 'context-row', '', selected(s.taskPage === 'tasks' && s.phase === i))).join('')}
    ${s.project === 1 ? `<h3 class="side-label">项目关联</h3>${links.map(([image, name, act]) =>
      btn(`${icon(image, 17)}<span class="truncate">${esc(name)}</span>`, act, 'context-row')).join('')}` : ''}
    </div>`
}

function tasksMain() {
  const project = currentProject()
  const title = btn(`<span class="truncate">${esc(project.name)}</span>${icon('down', 15)}`, 'projects', 'project-button', '切换项目')
  const tab = s.taskPage
  const action = { tasks: ['新建任务', 'newTask'], needs: ['新建需求', 'newNeed'], releases: ['新建发布', 'newRelease'] }[tab]
  const add = action ? (ui.small ? tool('add', action[0], action[1], 'compact-add', 22) : primary(...action, 'add')) : ''
  const top = header(title, add + tool('dots', '项目操作', 'projectMenu'), false)
  const pages = switches('taskPage', taskPages, tab, '项目视图', 'tabs')
  const view = { tasks: tasksWorkspace, needs: needsOverview, releases: releasesOverview, metrics: metricsOverview }[tab]
  return top + `<div class="project-page">${pages}${view()}</div>`
}

function tasksWorkspace() {
  const filterLabel = '筛选' + (isFiltered() ? ' · ' + [s.phase !== -1, s.tag, s.need].filter(Boolean).length : '')
  const selectedDisplay = displays.find(item => item[0] === s.display)
  const views = ui.small
    ? btn(icon(selectedDisplay[2], 17) + selectedDisplay[1] + icon('down', 12), 'viewMenu', 'btn small')
    : switches('display', displays, s.display, '任务布局')
  return `<div class="task-tools">
    ${views}
    <div class="task-controls">
      ${searchBox('taskQuery', '搜索任务', s.taskQuery)}
      ${button(filterLabel, 'filters', 'filter', 'btn-filter' + (isFiltered() ? ' active' : ''))}
    </div>
  </div>
  ${isFiltered() ? `<div class="active-filters">
    ${s.phase !== -1 ? tags(phases[s.phase], 'pine') : ''}${s.tag ? tags(s.tag) : ''}
    ${s.need ? tags(one(db.needs, s.need).title) : ''}${button('清除', 'clearTasks', 'close', 'small quiet')}</div>` : ''}
  <div class="task-view">${taskView()}</div>`
}

function taskView() {
  const items = filteredTasks()
  if (!projectTasks().length) return empty('这个项目还没有任务', primary('新建任务', 'newTask', 'add'), 'tasks')
  if (!items.length) return empty('未找到符合条件的任务', button('清除筛选', 'clearTasks'))
  return { board: boardView, list: listView, gantt: ganttView }[s.display](items)
}
function stateButton(task, full = true) {
  return btn(full ? phaseLabel(task.phase) : phaseMark(task.phase), 'status:' + task.id, 'state-button',
    '更改「' + task.title + '」的状态，当前' + phases[task.phase])
}
function taskTag(task) {
  return task.tag ? tags(task.tag) : ''
}
function listView(items) {
  const rows = items.map(task => {
    const need = one(db.needs, task.need)
    return `<div class="task-row">
      ${stateButton(task, !ui.small)}
      ${btn(`<span class="task-title truncate">${esc(task.title)}</span>
        <span class="task-details">${taskTag(task)}
          ${ui.small ? `<span>${phases[task.phase]}</span><span>${formatDate(task.due)}</span>` : ''}
        </span>`, 'task:' + task.id, 'task-name', task.title)}
      ${ui.small ? '' : `<span class="requirement truncate">${esc(need?.title || '独立任务')}</span>
        <time>${formatDate(task.due)}</time>`}
      <span class="numeric points">${task.points} 点</span>
    </div>`
  }).join('')
  return `<div class="scroll task-list" data-keep="tasks-${s.project}">
    ${ui.small ? '' : '<div class="task-row column-head"><span>状态</span><span>任务名称</span><span class="requirement">所属需求</span><span>截止日期</span><span class="points">估点</span></div>'}
    ${rows}<p class="total">${items.length} 项任务　·　${pointSum(items)} 点</p></div>`
}

function boardView(items) {
  return `<div class="board scroll" data-keep="board-${s.project}">${phases.map((label, index) => {
    const group = items.filter(t => t.phase === index)
    return `<section class="lane" data-lane="${index}">
      <header>${phaseLabel(index)}<small>${group.length}</small>${tool('add', '新增' + label + '任务', 'newTask:' + index, 'dense', 17)}</header>
      <div class="lane-body scroll" data-keep="lane-${index}">
        ${group.map(task => `<div class="task-card" draggable="true" data-drag="${task.id}">
          ${btn(`<strong>${esc(task.title)}</strong>${taskTag(task)}`, 'task:' + task.id, 'card-body')}
          <div class="card-meta">${stateButton(task, false)}<span>${formatDate(task.due)}</span><span>${task.points} 点</span></div>
        </div>`).join('') || '<p class="muted">暂无任务</p>'}
      </div></section>`
  }).join('')}</div>`
}

function ganttView(items) {
  const day = 86400000
  const times = items.flatMap(task => [task.start, task.due]).filter(Boolean).map(Date.parse)
  const low = times.length ? Math.min(...times) : Date.UTC(2026, 11, 10)
  const high = times.length ? Math.max(...times) : low + day * 14
  // 长周期也只画有限数量的刻度。
  const length = (high - low) / day + 1
  const step = Math.max(1, Math.ceil(length / 21))
  const count = Math.ceil(length / step)
  const scale = percent => (100 * percent / (count * step * day)).toFixed(3) + '%'
  const days = Array.from({ length: count }, (_, i) => new Date(low + i * step * day).toISOString().slice(0, 10))
  return `<div class="gantt scroll" data-keep="gantt-${s.project}">
    <div class="timescale" style="--ticks:${count}">
      <div class="time-row time-head"><strong>${days[0].slice(0, 4)} 年 · 任务</strong>
        <div class="ticks">${days.map(date => `<span>${date.slice(5).replace('-', '/')}</span>`).join('')}</div>
      </div>
      ${items.map(task => {
        const span = task.start && task.due
        const left = span ? scale(Date.parse(task.start) - low) : '0%'
        const width = span ? scale(Date.parse(task.due) - Date.parse(task.start) + day) : '0%'
        const text = span ? task.start + ' 至 ' + task.due : '未排期'
        return btn(`<span class="timeline-name">${phaseMark(task.phase)}<span class="truncate">${esc(task.title)}</span></span>
          <span class="plot">${span ? `<span class="bar state-${task.phase}" style="left:${left};width:${width}"></span>` : text}</span>`,
          'task:' + task.id, 'time-row', task.title + '，' + text)
      }).join('')}
    </div></div>`
}
function needsOverview() {
  const needs = projectNeeds()
  if (!needs.length) return empty('还没有需求', primary('新建需求', 'newNeed', 'add'), 'layers')
  return `<div class="scroll collection" data-keep="needs">${needs.map(need => {
    const children = projectTasks().filter(t => t.need === need.id)
    const count = children.filter(t => t.phase === 2).length
    return `<section class="need-block">
      ${titleBar(need.title, tool('edit', '编辑需求', 'need:' + need.id))}
      <p class="muted">${esc(need.description)}</p>
      <div class="need-progress"><progress value="${count}" max="${children.length || 1}"></progress>
        <small>已完成 ${count} / ${children.length}</small>${button('添加子任务', 'child:' + need.id, 'add', 'text-button small')}</div>
      ${children.map(task => `<div class="subtask">${stateButton(task, false)}
        ${btn(esc(task.title), 'task:' + task.id, 'truncate')}<small>${task.points} 点</small></div>`).join('')}
    </section>`
  }).join('')}</div>`
}

function releasesOverview() {
  const releases = db.releases.filter(r => r.project === s.project)
  if (!releases.length) return empty('还没有发布计划', primary('新建发布', 'newRelease', 'add'), 'calendar')
  return `<div class="scroll collection">${releases.map(item => {
    const site = one(db.sites, item.site)
    return `<section class="need-block">
      ${titleBar(item.name, tool('edit', '编辑发布计划', 'release:' + item.id))}
      <dl>${infoRow('目标日期', item.date)}${infoRow('项目', currentProject().name)}</dl>
      ${site ? button('查看站点 · ' + site.title, 'site:' + item.site, 'sites', 'text-button') : ''}
    </section>`
  }).join('')}</div>`
}

function metricsOverview() {
  const all = projectTasks()
  const finished = all.filter(task => task.phase === 2)
  const sum = pointSum(all)
  const number = (title, value, max) => `<div><span>${title}</span><p>${value}<small> / ${max}</small></p></div>`
  return `<div class="scroll collection metrics">
    <section class="need-block">
      <div class="numbers">
        ${number('已完成任务', finished.length, all.length)}
        ${number('已完成点数', pointSum(finished), sum)}
      </div>
      <h2>按状态查看</h2>
      ${phases.map((phase, i) => {
        const tasks = all.filter(t => t.phase === i)
        return btn(`${phaseLabel(i)}<span class="meter"><span style="width:${(tasks.length * 100 / (all.length || 1))}%"></span></span>
          <span class="metric-value">${tasks.length} 项 · ${pointSum(tasks)} 点</span>${icon('right', 16)}`,
        'byPhase:' + i, 'metric-row', '查看' + phase + '任务')
      }).join('')}
      <p class="hint">点数按示例任务的当前状态汇总。点击任一行，查看对应的任务。</p>
    </section></div>`
}

actions.projectMenu = (_, trigger) => menu(trigger, [
  ['项目详情', 'projectEdit', 'edit'], ['新建项目', 'newProject', 'add'],
  ['布局对比与演示', 'review', 'compare']
], '项目操作')
actions.projects = (_, trigger) => menu(trigger, [
  ...db.projects.map(p => [p.name, 'project:' + p.id, 'folder', p.id === s.project]),
  '-', ['新建项目', 'newProject', 'add']
], '选择项目')
actions.project = id => {
  s.project = +id
  s.list = false
  clearTaskFilters()
  render()
}
actions.taskPage = key => { s.taskPage = key; render() }
actions.display = key => { s.display = key; render() }
actions.viewMenu = (_, trigger) => menu(trigger, displays.map(([key, label, image]) =>
  [label, 'display:' + key, image, key === s.display]), '任务布局')
actions.byPhase = index => {
  clearTaskFilters()
  Object.assign(s, { taskPage: 'tasks', phase: +index, display: 'list', list: false })
  render()
}
actions.filters = () => editForm({
  title: '筛选任务', submit: '应用筛选',
  draft: { phase: s.phase, tag: s.tag, need: s.need },
  tabs: [
    ['状态与标签', d => field('状态', 'phase', d.phase, [[-1, '全部状态'], ...phases.map((p, i) => [i, p])])
      + field('标签', 'tag', d.tag, [['', '全部标签'], ...new Set(projectTasks().map(t => t.tag).filter(Boolean))])],
    ['所属需求', d => field('需求', 'need', d.need, [[0, '全部任务'], ...projectNeeds().map(n => [n.id, n.title])])]
  ],
  save: d => { Object.assign(s, { phase: +d.phase, tag: d.tag, need: +d.need }); render() }
})
actions.clearTasks = () => { clearTaskFilters(); render() }
inputHandlers.taskQuery = value => {
  s.taskQuery = value
  $('.task-view').innerHTML = taskView()
}

function activity(task, previous, note = '') {
  const before = previous?.phase === 2 ? previous.points : 0
  const delta = (task.phase === 2 ? task.points : 0) - before
  const changes = []
  if (!previous) changes.push('创建任务')
  else if (previous.phase !== task.phase) changes.push(phases[previous.phase] + ' → ' + phases[task.phase])
  if (delta) changes.push('完成点数 ' + (delta > 0 ? '+' : '') + delta)
  if (note.trim()) changes.push(note.trim())
  if (changes.length) task.log = [changes.join(' · '), ...(task.log || [])]
}

function taskRecord(d) {
  return field('示例附件', 'asset', d.asset || '', [['', '无附件'], '溪谷.webp']) +
    (d.asset ? `<details class="attachment"><summary>预览图片</summary><img src="${art}" alt="溪谷环线插图"></details>` : '') +
    field('添加进展', 'progress', d.progress, 'textarea') +
    `<div class="activity"><h3>变更记录</h3>${(d.log || []).map(item => `<p>${esc(item)}</p>`).join('') ||
      '<p>还没有变更记录。</p>'}</div>`
}

function changeStatus(id, phase) {
  const task = one(db.tasks, id)
  const old = task.phase
  task.phase = phase
  activity(task, { phase: old, points: task.points })
  render()
  if (old !== phase) tell('已移至「' + phases[phase] + '」')
}
actions.status = (id, trigger) => menu(trigger,
  phases.map((phase, index) => [phase, 'changeStatus:' + id + ',' + index, '', one(db.tasks, id).phase === index]), '选择任务状态')
actions.changeStatus = value => changeStatus(...value.split(',').map(Number))

// 拖动只接受同一看板内发起的任务。状态按钮提供等价的触控和键盘路径。
let moving = null
root.addEventListener('dragstart', event => {
  const card = event.target.closest('[data-drag]')
  if (!card) return
  moving = +card.dataset.drag
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData('text/plain', String(moving))
})
root.addEventListener('dragover', event => {
  if (!moving) return
  const lane = event.target.closest('[data-lane]')
  if (lane) event.preventDefault()
  $$('.lane').forEach(el => el.classList.toggle('target', lane === el))
})
function endMove() {
  moving = null
  $$('.lane.target').forEach(el => el.classList.remove('target'))
}
root.addEventListener('drop', event => {
  const lane = event.target.closest('[data-lane]')
  if (moving && lane) { event.preventDefault(); changeStatus(moving, +lane.dataset.lane) }
  endMove()
})
root.addEventListener('dragend', endMove)

function taskEditor(task, defaults = {}) {
  const draft = task ? { ...task } : {
    project: s.project, title: '', phase: s.phase < 0 ? 0 : s.phase, points: 1,
    start: '2026-12-20', due: '2026-12-27', description: '', tag: s.tag, doc: 0, need: s.need, ...defaults
  }
  const projectOptions = db.projects.map(item => [item.id, item.name])
  const docOptions = db.docs.filter(doc => !isPhoto(doc)).map(d => [d.id, d.name])
  const linked = draft.doc ? one(db.docs, draft.doc) : null
  editForm({
    title: task ? '编辑任务' : '新建任务', type: 'drawer',
    draft, tabs: [
      ['内容', d => field('任务名称', 'title', d.title) +
        field('描述', 'description', d.description, 'textarea') +
        field('状态', 'phase', d.phase, phases.map((p, index) => [index, p])) +
        field('标签', 'tag', d.tag)],
      ['排期', d => field('计划开始', 'start', d.start, 'date') +
        field('截止日期', 'due', d.due, 'date') +
        field('工作量（点）', 'points', d.points, 'number', '示例按非负点数汇总。')],
      ['关联', d => {
        const needs = db.needs.filter(n => n.project === +d.project).map(n => [n.id, n.title])
        return field('项目', 'project', d.project, projectOptions)
          + field('所属需求', 'need', d.need, [[0, '独立任务'], ...needs])
          + field('关联文档', 'doc', d.doc, [[0, '未关联'], ...docOptions])
          + (linked && linked.id === +d.doc && task ?
            button('打开已关联文档', 'taskDoc:' + linked.id, 'open', 'text-button') : '')
      }],
      ['附件与记录', taskRecord]
    ],
    change: (key, d) => {
      if (key === 'asset') { drawLayer(); $('#edit-asset', layer).focus() }
      if (key === 'project') { d.need = 0; drawLayer() }
    },
    check: d => {
      if (!d.title.trim()) return [0, 'title', '请填写任务名称']
      if (d.start && d.due && d.start > d.due) return [1, 'due', '截止日期不能早于计划开始日期']
      if (d.points === '' || !Number.isFinite(+d.points) || +d.points < 0) return [1, 'points', '请输入非负点数']
    },
    save: d => {
      const id = task?.id || nextId(db.tasks)
      const update = { ...d, title: d.title.trim(), id, points: +d.points, phase: +d.phase,
        project: +d.project, need: +d.need, doc: +d.doc }
      activity(update, task, d.progress)
      delete update.progress
      if (task) Object.assign(task, update)
      else db.tasks.push(update)
      if (s.module === 'tasks' && !task && s.taskPage === 'tasks') {
        s.project = +d.project
        if (!filteredTasks().includes(update)) clearTaskFilters()
      }
      if (s.module === 'knowledge' && !task && !ui.small && !ui.medium) s.panel = 'info'
      render()
      tell(task ? '任务修改已保存在演示中' : '已添加到「' + one(db.projects, d.project).name + '」')
    }
  })
}

actions.task = id => taskEditor(one(db.tasks, id))
actions.taskDoc = id => { closeLayer(); actions.doc(id) }
actions.newTask = index => taskEditor(null, index !== '' ? { phase: +index } : {})
actions.child = id => taskEditor(null, { need: +id, phase: 0 })
actions.fromDoc = () => taskEditor(null, {
  doc: s.doc, description: '关联笔记《' + shortName(currentFile().name) + '》', tag: '', need: 0, phase: 0
})
function projectEdit(project) {
  editForm({
    title: project ? '项目详情' : '新建项目', draft: project ? { ...project } : { name: '', info: '', parent: 0 },
    tabs: [
      ['项目信息', d => field('项目名称', 'name', d.name) + field('说明', 'info', d.info, 'textarea')],
      ['项目层级', d => {
        const canParent = item => {
          for (let cur = item; cur; cur = one(db.projects, cur.parent)) if (cur === project) return false
          return true
        }
        return field('上级项目', 'parent', d.parent, [[0, '无上级项目'],
          ...db.projects.filter(canParent).map(p => [p.id, p.name])])
      }]
    ],
    check: d => !d.name.trim() && [0, 'name', '请填写项目名称'],
    save: d => {
      const value = { ...d, name: d.name.trim(), parent: +d.parent }
      if (project) Object.assign(project, value)
      else { value.id = nextId(db.projects); db.projects.push(value) }
      actions.project(value.id)
    }
  })
}
actions.projectEdit = () => projectEdit(currentProject())
actions.newProject = () => projectEdit(null)

function needEditor(need) {
  editForm({
    title: need ? '编辑需求' : '新建需求', draft: need ? { ...need } : { title: '', description: '', project: s.project },
    tabs: [['需求内容', d => field('需求名称', 'title', d.title) + field('详细说明', 'description', d.description, 'textarea')]],
    check: d => !d.title.trim() && [0, 'title', '请填写需求名称'],
    save: d => {
      if (need) Object.assign(need, d)
      else db.needs.push({ ...d, id: nextId(db.needs) })
      render()
    }
  })
}
actions.need = id => needEditor(one(db.needs, id))
actions.newNeed = () => needEditor(null)

function releaseEditor(release) {
  editForm({
    title: release ? '编辑发布计划' : '新建发布计划',
    draft: release ? { ...release } : { project: s.project, name: '', date: '2026-12-31', site: 0 },
    tabs: [
      ['发布计划', d => field('名称', 'name', d.name) + field('目标日期', 'date', d.date, 'date')],
      ['站点', d => field('关联站点', 'site', d.site, [[0, '未关联'], ...db.sites.map(item => [item.id, item.title])])]
    ],
    check: d => !d.name.trim() ? [0, 'name', '请填写发布名称'] : !d.date ? [0, 'date', '请选择目标日期'] : null,
    save: d => {
      d.site = +d.site
      if (release) Object.assign(release, d)
      else db.releases.push({ ...d, id: nextId(db.releases) })
      render()
    }
  })
}
actions.release = id => releaseEditor(one(db.releases, id))
actions.newRelease = () => releaseEditor(null)
views.tasks = { side: tasksSide, main: tasksMain }
