// 原型只在当前页面内运行。交互键来自固定动作表，正文和输入均作为文本处理。
const $ = (selector, root = document) => root.querySelector(selector)
const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector))
const esc = value => String(value ?? '').replace(/[&<>"']/g, ch =>
  ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[ch])
const one = (items, id) => items.find(item => item.id === Number(id))
const nextId = items => Math.max(0, ...items.map(item => item.id)) + 1
const matchText = (text, query) => text.toLowerCase().includes(query.trim().toLowerCase())
const art = 'assets/valley.webp'
const brand = '<img class="brand" src="../assets/cairn.svg" width="82" height="24" alt="Cairn">'
const sections = { knowledge: '知识库', tasks: '任务', sites: '站点', settings: '设置' }
const views = {}
const actions = {}
const inputHandlers = {}
const db = makeSamples()
const s = {
  layout: 'a', scene: '', module: 'knowledge', list: false, folded: false,
  space: 1, doc: 2, branches: new Set([1]), filter: '', folder: 0,
  page: 1, scale: 100, interactive: true, failed: false,
  mode: 'preview', panel: '', revision: -1, editing: null, dark: false, focus: false, wide: false,
  project: 1, taskPage: 'tasks', display: 'list', taskQuery: '', phase: -1, tag: '', need: 0,
  site: 1, siteVersion: 0, pref: 'connect', device: 'web', offline: false, queued: 0
}
const ui = {
  small: false, medium: false, width: 0, simulate: false, layer: null, toastHandle: null
}
const frame = $('#viewport')
const root = $('#workspace')
const layer = $('#layer')
const pop = $('#popover')
const currentFile = () => one(db.docs, s.doc)
const currentProject = () => one(db.projects, s.project)
const currentSite = () => one(db.sites, s.site)
const dirty = () => s.editing !== null && s.editing !== currentFile()?.body
const hasList = () => s.module !== 'tasks' || db.projects.length > 1
const primary = (label, act, image = '') => button(label, act, image, 'primary')
const btn = (content, act, classes = '', label = '', attrs = '') =>
  `<button type="button" data-do="${esc(act)}" class="${classes}"${label ? ` aria-label="${esc(label)}" title="${esc(label)}"` : ''} ${attrs}>${content}</button>`
const button = (label, act, image = '', classes = 'outline', attrs = '') =>
  btn(`${icon(image, 16)}<span>${esc(label)}</span>`, act, `btn ${classes}`, '', attrs)
const tool = (image, label, act, classes = '', size = 18, attrs = '') =>
  btn(icon(image, size), act, `tool ${classes}`, label, attrs)
const selected = on => on ? 'aria-current="true"' : ''
const pressed = on => `aria-pressed="${Boolean(on)}"`
const titleBar = (title, extra = '') => `<div class="section-head"><h2>${esc(title)}</h2>${extra}</div>`
const empty = (title, extra = '', image = 'search') =>
  `<div class="empty">${icon(image, 28)}<strong>${esc(title)}</strong>${extra}</div>`
const crumb = (label, act = '') => act
  ? btn(esc(label), act, 'crumb truncate', label)
  : `<span class="crumb truncate" title="${esc(label)}">${esc(label)}</span>`
const trail = (...items) => `<div class="path">${items.filter(Boolean).join(icon('right', 13))}</div>`
const infoRow = (key, value) => `<div class="info-row"><dt>${esc(key)}</dt><dd>${esc(value)}</dd></div>`
const tags = (text, cls = '') => `<span class="tag ${cls}">${esc(text)}</span>`
const searchBox = (key, label, query) =>
  `<label class="search-box">${icon('search', 16)}<input type="search" value="${esc(query)}" data-input="${key}" placeholder="${esc(label)}" aria-label="${esc(label)}"></label>`

function switches(group, items, current, name, kind = 'segments') {
  return `<div class="${kind}" role="group" aria-label="${esc(name)}">${items.map(([id, label, image]) =>
    button(label, group + ':' + id, image, 'choice', pressed(String(current) === String(id)))).join('')}</div>`
}

function tell(text) {
  const feedback = $('#feedback')
  feedback.textContent = text
  clearTimeout(ui.toastHandle)
  ui.toastHandle = setTimeout(() => { feedback.textContent = '' }, 2800)
}

function dispatch(command, from) {
  const [key, value = ''] = command.split(':')
  if (!Object.hasOwn(actions, key)) throw new Error('未定义的原型动作 ' + key)
  actions[key](value, from)
}

// 保留上一次渲染仍然存在的滚动区域与键盘位置。
function rememberPosition(node) {
  const active = document.activeElement
  const key = node.contains(active) && active.closest('[data-do]')?.dataset.do
  const offsets = new Map($$('[data-keep]', node).map(el => [el.dataset.keep, [el.scrollTop, el.scrollLeft]]))
  return () => {
    if (key) $$('[data-do]', node).find(el => el.dataset.do === key)?.focus({ preventScroll: true })
    for (const el of $$('[data-keep]', node)) {
      const pos = offsets.get(el.dataset.keep)
      if (pos) el.scrollTo(pos[1], pos[0])
    }
  }
}

function measure() {
  const width = frame.clientWidth
  const height = frame.clientHeight
  ui.width = width
  ui.small = width <= 760 || (width <= 1023 && height < 520 && matchMedia('(pointer: coarse)').matches)
  ui.medium = !ui.small && width < 1024
  document.body.dataset.layout = ui.small ? 'compact' : ui.medium ? 'medium' : 'wide'
  document.body.dataset.narrow = width < 365 ? 'true' : 'false'
  document.body.dataset.variant = s.layout
}

function navEntry(key) {
  return btn(`${icon(key, ui.small ? 21 : 18)}<span>${sections[key]}</span>`,
    'module:' + key, 'nav-entry', '', selected(s.module === key))
}

function reviewButton(short = false) {
  return short
    ? tool('compare', '交互稿与布局对比', 'review')
    : btn(`${icon('compare', 17)}<span>布局对比</span><span class="demo-key">交互稿 ${s.layout.toUpperCase()}</span>`,
      'review', 'review-link')
}

function sidebar(view, double) {
  const sync = s.device === 'desktop' && s.module === 'knowledge'
    ? button(s.offline ? `离线 · 待同步 ${s.queued} 项` : '已同步', 'sync', s.offline ? 'offline' : 'cloud', 'sync-link')
    : ''
  return `<aside class="side" aria-label="工作台导航">
    <div class="brand-row">${brand}${tool('sidebar', '收起侧栏', 'fold')}</div>
    <div class="global-search">${btn(`${icon('search', 17)}搜索<kbd>${navigator.platform.includes('Mac') ? '⌘' : 'Ctrl'} K</kbd>`,
      'search', 'search-launch', '搜索空间、文档、站点和标签')}</div>
    <nav class="modules" aria-label="主要模块">${Object.keys(sections).slice(0, 3).map(navEntry).join('')}</nav>
    <div class="context">${view.side(double)}</div>
    <div class="foot">${sync}${navEntry('settings')}${reviewButton()}</div>
  </aside>`
}

function header(left, right = '', back = true, cls = '') {
  const open = !ui.small && (s.folded || s.focus) ? tool('sidebar', '展开侧栏', 'fold') : ''
  const prev = ui.small && back ? tool('left', '返回列表', 'back', '', 22) : ''
  return `<header class="topbar ${cls}">${prev}${open}${left}<div class="operations">${right}</div></header>`
}

function mobileList(view) {
  const title = s.module === 'settings' ? '个人设置' : sections[s.module]
  return `<main class="mobile-list">
    ${header(`<h1>${title}</h1>`, tool('search', '搜索', 'search') + reviewButton(true), false)}
    ${view.mobile ? view.mobile() : view.side(false)}
  </main>`
}

function render() {
  const restore = rememberPosition(root)
  const view = views[s.module]
  const list = ui.small && s.list && hasList()
  const aside = !ui.small && !s.folded && !s.focus
  const double = aside && s.layout === 'b' && !ui.medium && !!view.middle && s.mode !== 'split'
  const bottom = ui.small && !s.focus
  if (s.scene) {
    root.innerHTML = specialScene()
  } else {
    root.innerHTML = `<div class="shell${double ? ' triple' : ''}${s.focus ? ' focus' : ''}">
      ${aside ? sidebar(view, double) : ''}
      ${double ? `<section class="index-pane" aria-label="列表">${view.middle()}</section>` : ''}
      ${list ? mobileList(view) : `<main class="content">${view.main()}</main>`}
      ${bottom ? `<nav class="bottom" aria-label="主要模块">${Object.keys(sections).map(navEntry).join('')}</nav>` : ''}
    </div>`
  }
  restore()
  if (!s.scene && !list) view.ready?.()
}

function guard(next) {
  if (!dirty()) return next()
  confirmAction('有未保存的修改', '离开会丢弃这篇笔记的草稿。可以取消并返回编辑。', '丢弃并离开', () => {
    s.editing = null
    s.failed = false
    render()
    next()
  }, true)
}

function go(module, list = false, change = () => {}) {
  guard(() => {
    Object.assign(s, { module, list, scene: '', failed: false, page: 1, scale: 100, interactive: true, panel: '', focus: false, mode: 'preview', revision: -1, editing: null })
    ui.quote = ''
    change()
    render()
  })
}

actions.module = key => {
  if (key === s.module && !ui.small && !s.focus) return
  go(key, ui.small && (key === s.module || key === 'settings' || key === 'sites' || key === 'knowledge'))
}
actions.fold = () => {
  if (s.focus) { s.focus = false; s.folded = false }
  else s.folded = !s.folded
  render()
}
actions.back = () => go(s.module, true)
actions.close = () => closeLayer()
actions.dismiss = () => pop.close()
// 轻量操作使用锚定菜单，紧凑屏改为内嵌底部菜单。
function menu(trigger, items, name = '操作菜单') {
  const box = trigger.getBoundingClientRect()
  pop.ariaLabel = name
  pop.innerHTML = `<div class="scroll">${items.filter(Boolean).map(item => {
    if (item === '-') return '<hr>'
    const [label, act, image, active, cls = ''] = item
    return btn(`${icon(image, 17)}<span>${esc(label)}</span>${active ? icon('check', 16) : ''}`, act,
      'menu-item ' + cls, '', active == null ? '' : pressed(active))
  }).join('')}</div>`
  if (!pop.open) pop.showModal()
  const host = frame.getBoundingClientRect()
  const w = pop.offsetWidth
  const h = pop.offsetHeight
  const left = Math.min(Math.max(host.left + 8, box.right - w), host.right - w - 8)
  const top = box.bottom + 6 + h <= host.bottom ? box.bottom + 6 : Math.max(host.top + 8, box.top - h - 6)
  pop.style.left = (ui.small ? host.left + (host.width - w) / 2 : left) + 'px'
  pop.style.top = (ui.small ? host.bottom - h - 8 : top) + 'px'
  $('button', pop)?.focus({ preventScroll: true })
}

function openLayer(options) {
  const last = document.activeElement?.closest('[data-do]')?.dataset.do
  ui.layer = {
    tab: 0, title: '', body: '', footer: '', type: '', last: ui.layer?.last || last, ...options
  }
  drawLayer()
}

function drawLayer() {
  const item = ui.layer
  const { title, type, tabs, tab, body, footer, focus, ready, error } = item
  const evalPart = part => typeof part === 'function' ? part(item) : part
  const content = evalPart(tabs ? tabs[tab][1] : body)
  const buttons = evalPart(footer)
  layer.className = type
  layer.innerHTML = `<div class="dialog-wrap">
    <header class="dialog-title"><h2 id="layerTitle">${esc(title)}</h2>${tool('close', '关闭', 'close')}</header>
    ${tabs ? switches('tab', tabs.map(([label], i) => [i, label]), tab, title, 'tabs') : ''}
    <div class="dialog-body scroll">${content}
      ${error ? `<p role="alert" id="errorText" class="error-text">${esc(error.message)}</p>` : ''}</div>
    ${buttons ? `<footer class="dialog-foot">${buttons}</footer>` : ''}
  </div>`
  if (!layer.open) layer.showModal()
  const invalid = error && $(`[data-field="${error.field}"]`, layer)
  if (invalid) {
    invalid.setAttribute('aria-invalid', 'true')
    invalid.setAttribute('aria-describedby', 'errorText')
    invalid.after($('#errorText', layer))
    invalid.focus()
  } else {
    const target = (focus && $(focus, layer)) || $('.tabs [aria-pressed="true"]', layer) || $('button', layer)
    target?.focus({ preventScroll: true })
    if (tabs) $('.tabs [aria-pressed="true"]', layer)?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  }
  ready?.()
}

function closeLayer() {
  if (!ui.layer) return
  const last = ui.layer.last
  ui.layer = null
  layer.close()
  layer.replaceChildren()
  if (last) $$('[data-do]', root).find(el => el.dataset.do === last)?.focus({ preventScroll: true })
}

function confirmAction(title, message, label, yes, danger = false) {
  openLayer({
    type: 'confirm', title, body: `<p>${esc(message)}</p>`,
    footer: button('取消', 'close') + button(label, 'accept', '', danger ? 'danger' : 'primary'),
    accept: () => { closeLayer(); yes() }
  })
}
actions.accept = () => ui.layer.accept()
actions.tab = value => {
  ui.layer.tab = Number(value)
  ui.layer.error = null
  drawLayer()
}

// 一份表单草稿跨页保存。校验只处理第一个错误，并将焦点带回该字段。
function editForm({ title, tabs, draft, check, save, submit = '保存', type = '', hint = '', tab = 0, change }) {
  openLayer({
    title, type: 'edit-form ' + type, draft, change, tab,
    tabs: tabs.map(([label, body]) => [label, () => body(draft)]),
    footer: (hint ? `<small>${esc(hint)}</small>` : '') + button('取消', 'close') + primary(submit, 'accept'),
    accept() {
      const problem = check?.(draft)
      if (problem) {
        const [tab, field, message] = problem
        Object.assign(this, { tab, error: { field, message } })
        drawLayer()
        return
      }
      closeLayer()
      save(draft)
    }
  })
}

function field(label, name, value, kind = 'text', extra = '') {
  const attrs = `data-field="${name}" id="edit-${name}"${extra ? ' aria-describedby="tip-' + name + '"' : ''}`
  let control
  if (kind === 'textarea') {
    control = `<textarea ${attrs} rows="4">${esc(value)}</textarea>`
  } else if (Array.isArray(kind)) {
    control = `<select ${attrs}>${kind.map(option => {
      const [key, text] = Array.isArray(option) ? option : [option, option]
      return `<option value="${esc(key)}"${String(value) === String(key) ? ' selected' : ''}>${esc(text)}</option>`
    }).join('')}</select>`
  } else {
    control = `<input ${attrs} type="${kind}" value="${esc(value)}" autocomplete="off">`
  }
  return `<div class="field"><label for="edit-${name}">${esc(label)}</label>${control}${extra
    ? `<small id="tip-${name}">${esc(extra)}</small>` : ''}</div>`
}

function singleInput(title, label, initial, save, check, kind = 'text') {
  openLayer({
    title, type: 'edit-form', draft: { value: initial }, focus: '[data-field]',
    body: item => field(label, 'value', item.draft.value, kind),
    footer: button('取消', 'close') + primary('保存', 'accept'),
    accept() {
      const value = this.draft.value.trim()
      const issue = !value ? '请填写' + label : check?.(value)
      if (issue) { this.error = { field: 'value', message: issue }; drawLayer(); return }
      closeLayer()
      save(value)
    }
  })
}

function editDraft(el) {
  const item = ui.layer
  const key = el.dataset.field
  item.draft[key] = el.value
  if (item.error?.field === key) {
    item.error = null
    el.removeAttribute('aria-invalid')
    $('#errorText', layer)?.remove()
  }
  item.change?.(key, item.draft)
}

function searchItems(query) {
  const found = []
  if (!s.offline) db.spaces.forEach(space => found.push(['knowledge', space.name, '知识空间', 'space:' + space.id]))
  db.docs.forEach(doc => {
    if (s.offline && (isPhoto(doc) || doc.space !== 1 || !matchText(doc.body, query))) return
    const title = one(db.spaces, doc.space).name
    const raw = doc.body.replace(/^# .+|!\[.+\]\(.+\)/gm, '').trim().replace(/\s+/g, ' ')
    const pos = raw.toLowerCase().indexOf(query.trim().toLowerCase())
    const excerpt = pos >= 0 && query.trim() ? raw.slice(Math.max(0, pos - 6), pos + 34) : ''
    const labels = s.offline ? '' : doc.tags?.map(tag => '#' + tag).join(' ')
    found.push([fileIcon(doc), doc.name, [title, labels, excerpt].filter(Boolean).join(' · '), 'doc:' + doc.id, doc.body])
  })
  if (!s.offline) db.sites.forEach(site => found.push(['sites', site.title, '站点', 'site:' + site.id]))
  return found.filter(([, title, text, , raw]) => matchText(title + ' ' + text + ' ' + (raw || ''), query))
}

function searchResults(query) {
  const hits = searchItems(query)
  return hits.length ? hits.map(([image, label, detail, act]) =>
    btn(`${icon(image, 18)}<span class="entry-text"><strong>${esc(label)}</strong><small>${esc(detail)}</small></span>${icon('right', 15)}`,
      act, 'result', '', 'data-result')).join('')
    : empty(s.offline ? '缓存中没有匹配的文档' : '没有匹配的空间、文档或站点', button('清除搜索', 'clearSearch'))
}
actions.search = (text = '') => openLayer({
  title: '搜索', type: 'search-dialog', focus: 'input',
  body: searchBox('global', s.offline ? '搜索缓存正文' : '搜索空间、文档、站点和标签', text) +
    (s.offline ? '<p class="offline-warning">离线演示 · 仅搜索「山野手记」的缓存正文。</p>' : '') +
    `<div class="results">${searchResults(text)}</div>`
})
inputHandlers.global = value => {
  $('.results', layer).innerHTML = searchResults(value)
  $('.results', layer).scrollTop = 0
}
actions.clearSearch = () => {
  const input = $('input', layer)
  input.value = ''
  input.focus()
  inputHandlers.global('')
}
