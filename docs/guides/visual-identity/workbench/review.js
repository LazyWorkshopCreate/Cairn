// 评审入口仅属于原型。比较时保留浏览位置与未保存的编辑。
function layoutSketch(layout) {
  return `<span class="sketch" aria-hidden="true">
    <span class="mini-nav"><i></i><i></i><i></i><i></i><i></i>${layout === 'a' ? '<i></i><i></i><i></i>' : ''}</span>
    ${layout === 'b' ? '<span class="mini-list"><i></i><i></i><i></i><i></i></span>' : ''}
    <span class="mini-page"><i></i><i></i><i></i><i></i><i></i></span>
  </span>`
}
function comparison() {
  const layouts = [
    ['a', 'A　合并侧栏', '推荐', '文件树和模块共用一栏。保留上下级关系，编辑时有更宽的工作区。', '列表里只能看到文件名。'],
    ['b', 'B　分栏速览', '浏览', '中栏显示摘要和缩略图。只记得文章内容时，可以逐篇比对。', '中栏占用宽度，并排编辑时收起。']
  ]
  return `<div class="choices">${layouts.map(([key, name, tag, description, cost]) => {
    const active = key === s.layout
    return btn(`${layoutSketch(key)}
      <span class="layout-name">${name}${tags(tag, key === 'a' ? 'pine' : '')}</span>
      <span>${description}</span><small>${cost}</small>
      <span class="layout-go">${active ? '当前布局' + icon('check', 16) : '切换到 ' + key.toUpperCase() + icon('arrow', 16)}</span>`,
      'layout:' + key, 'layout-option', '', pressed(active))
  }).join('')}</div>
    <p class="comparison-tip">${ui.small ? '手机上，点左上角返回即可比较文件树和摘要列表。' :
      ui.medium ? '当前宽度下，文件树和摘要列表都会和正文并列。' :
      '在知识库里切换布局，可以保留当前文档和草稿。任务、站点和设置沿用同一套操作。'}</p>`
}

const stops = [
  ['read', 'knowledge', '阅读文档', '查看目录、批注与历史版本'],
  ['split', 'split', '编辑手记', '修改源码，保存后查看预览'],
  ['tasks', 'tasks', '推进任务', '筛选、切换看板与甘特图'],
  ['metrics', 'gantt', '检查进度', '点按统计数据查看对应任务'],
  ['sites', 'sites', '管理站点', '预览历史版本，体验回滚'],
  ['settings', 'settings', '个人设置', '检查设备、会话和分享范围'],
  ['offline', 'offline', '桌面端离线', '保存修改后模拟恢复连接'],
  ['visitor', 'link', '只读分享页', '体验收件人看到的单篇文档'],
  ['html', 'code', 'HTML 手卡', '切换交互与文档批注视图'],
  ['pdf', 'file', 'PDF 折页', '翻页、放大与适合宽度'],
  ['retry', 'warning', '保存失败', '检查草稿保留与重试路径'],
  ['unpaired', 'lock', '未配对引导', '查看首次连接时的空白状态']
]
function guide() {
  return `<div class="guide">${stops.map(([key, image, title, text]) =>
    btn(`${icon(image, 20)}<span class="entry-text"><strong>${title}</strong><small>${text}</small></span>${icon('right', 16)}`,
      'stop:' + key, 'result')).join('')}</div>`
}

function original() {
  return `<figure class="original"><img alt="现有工作台打开示例文章的截图" src="assets/current-${ui.small ? 'phone' : 'wide'}.png">
    <figcaption>现有工作台的实拍截图，使用独立的示例资料。${ui.small ? '390 × 844' : '1440 × 960'} px</figcaption></figure>`
}
actions.review = () => openLayer({
  title: 'Cairn 工作台 · 交互设计稿', type: 'review',
  tabs: [['布局对比', comparison], ['体验路径', guide], ['现有界面', original]],
  footer: `<small>仅用示例数据，刷新页面即可复原。</small>${ui.simulate || innerWidth > 760 ?
    button(ui.simulate ? '桌面尺寸' : '手机尺寸', 'simulate', ui.simulate ? 'monitor' : 'mobile') : ''}
    ${primary('继续体验', 'close')}`
})
actions.layout = key => {
  closeLayer()
  s.layout = key
  s.folded = false
  s.focus = false
  s.folder = 0
  s.filter = ''
  measure()
  render()
  if (ui.simulate) studioBar()
  if (s.module === 'knowledge' && ui.small && !s.list) tell('点左上角返回，查看' + (key === 'b' ? '摘要列表' : '文件树'))
}
function studioBar() {
  $('#studio').innerHTML = `${brand}
    ${switches('layout', [['a', 'A · 合并侧栏'], ['b', 'B · 分栏速览']], s.layout, '方案')}
    <div class="row">${button('体验路径', 'routeMenu', 'list', 'quiet')}${button('返回桌面', 'simulate', 'monitor')}</div>`
}
function previewPhone(active) {
  ui.simulate = active
  document.body.classList.toggle('simulator', active)
  $('#studio').hidden = !active
  if (active) studioBar()
  else $('#studio').replaceChildren()
}
actions.routeMenu = () => { actions.review(); actions.tab(1) }
actions.simulate = () => {
  closeLayer()
  previewPhone(!ui.simulate)
  measure()
  render()
}

function demoDoc(mode, offline = false) {
  go('knowledge', false, () => {
    Object.assign(s, { space: 1, doc: 2, mode, folder: 0, filter: '', offline, device: offline ? 'desktop' : 'web', dark: false })
    s.branches.add(1)
  })
}
function demoTasks(taskPage = 'tasks', display = 'list') {
  go('tasks', false, () => {
    Object.assign(s, { project: 1, taskPage, display, phase: -1, tag: '', need: 0, taskQuery: '' })
  })
}
const tour = {
  read: () => demoDoc('preview'),
  split: () => demoDoc('split'),
  tasks: () => demoTasks(),
  board: () => demoTasks('tasks', 'board'),
  gantt: () => demoTasks('tasks', 'gantt'),
  metrics: () => demoTasks('metrics'),
  sites: () => go('sites', false, () => { s.site = 1; s.siteVersion = 0 }),
  settings: () => go('settings', false, () => { s.device = 'web'; s.offline = false; s.pref = 'connect' }),
  offline: () => demoDoc('edit', true),
  visitor: () => go('knowledge', false, () => {
    s.scene = 'share'
    s.visitor = { doc: 2, scope: 0, source: 2, gate: false }
  }),
  html: () => actions.doc(13),
  pdf: () => actions.doc(14),
  retry: () => go('knowledge', false, () => {
    Object.assign(s, { doc: 2, space: 1, mode: 'edit', failed: true, offline: false, folder: 0, filter: '' })
    s.editing = currentFile().body + '\n\n补记，下一次记得带上望远镜。'
    s.branches.add(1)
  }),
  unpaired: () => go('settings', false, () => { s.scene = 'unpaired' })
}
actions.stop = key => {
  closeLayer()
  s.folded = false
  tour[key]()
}
