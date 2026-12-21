// 知识库。两种布局共享当前文件、编辑草稿和阅读选项。
const isPhoto = doc => doc.name.endsWith('.webp')
const fileIcon = doc => doc.sample === 'HTML' ? 'code' : isPhoto(doc) ? 'image' : 'file'
const spaceFiles = () => db.docs.filter(doc => doc.space === s.space)
const childrenOf = doc => db.docs.filter(child => child.parent === doc.id)
const shortName = name => name.replace(/\.md$/, '')
const excerpt = doc => isPhoto(doc) ? '溪谷环线 · 插图' :
  doc.body.split('\n## ')[0].replace(/^# .+|!\[.+\]\(.+\)/gm, '').replace(/^- \[[ xX]\]\s*/gm, '').replace(/[#*|]/g, '').trim().replace(/\s+/g, ' ').slice(0, 64) || '空白笔记'

function ancestors(doc) {
  const chain = []
  for (let next = doc; next.parent;) {
    next = one(db.docs, next.parent)
    chain.unshift(next)
  }
  return chain
}

function tree(parent = 0, depth = 0) {
  return spaceFiles().filter(doc => doc.parent === parent).map(doc => {
    const has = childrenOf(doc).length
    const open = has && s.branches.has(doc.id)
    const toggle = has
      ? tool(open ? 'down' : 'right', (open ? '收起' : '展开') + doc.name, 'branch:' + doc.id, 'dense', 14, `aria-expanded="${!!open}"`)
      : '<span class="tree-spacer"></span>'
    const text = isPhoto(doc) || doc.sample ? esc(doc.name) : `${esc(shortName(doc.name))}<span class="ext">.md</span>`
    const active = s.doc === doc.id
    return `<div class="tree-row${active ? ' active' : ''}" style="--depth:${Math.min(depth, 4)}">${toggle}
      ${btn(`${icon(fileIcon(doc), 16)}<span class="truncate">${text}</span>`,
        'doc:' + doc.id, 'doc-name', doc.name, selected(active))}
    </div>${open ? tree(doc.id, depth + 1) : ''}`
  }).join('')
}

function folderChoices() {
  const entries = [{ id: 0, name: '全部文件' }, ...spaceFiles().filter(d => childrenOf(d).length)]
  return entries.map(item => btn(
    `${icon(item.id ? 'folder' : 'layers', 17)}<span class="truncate">${esc(shortName(item.name))}</span>
    <small>${item.id ? childrenOf(item).length + 1 : spaceFiles().length}</small>`,
    'folder:' + item.id, 'context-row', item.name, selected(s.folder === item.id)
  )).join('')
}

function spacePicker(double) {
  const name = one(db.spaces, s.space).name
  return `<div class="side-heading">
    ${btn(`<span class="truncate">${esc(name)}</span>${icon('down', 14)}`, 'spaces', '', '切换知识空间')}
    ${tool('dots', '空间操作', 'spaceMenu', 'dense', 17)}
    ${double ? '' : tool('add', '新建文档', 'newDoc', 'dense', 19)}
  </div>`
}

function knowledgeSide(double) {
  const showPreview = s.layout === 'b' && !double
  return spacePicker(double) + (showPreview ? fileList(false)
    : `<div class="side-scroll" data-keep="tree-${s.space}">${double ? folderChoices() : tree()}</div>`)
}

function filePreviews() {
  const filtered = spaceFiles().filter(doc =>
    (!s.folder || doc.id === s.folder || doc.parent === s.folder) && matchText(doc.name, s.filter))
  if (!filtered.length) return empty('没有匹配的文件', button('清除筛选', 'resetFiles'))
  return filtered.map(doc => {
    const thumb = isPhoto(doc) || doc.body.includes('](溪谷.webp)')
    return btn(`<span class="summary-copy"><strong class="truncate">${esc(doc.name)}</strong>
      <span>${esc(doc.summary || excerpt(doc))}</span></span>${thumb ? `<img src="${art}" width="62" height="48" alt="">` : ''}`,
      'doc:' + doc.id, 'file-summary', doc.name, selected(doc.id === s.doc))
  }).join('')
}

function fileList(heading = true) {
  return `${heading ? `<div class="index-title"><h2 class="truncate">${s.folder ? esc(shortName(one(db.docs, s.folder).name)) : '全部文件'}</h2>
    ${button('新建', 'newDoc', 'add', 'outline small')}</div>` : ''}
    <div class="filter-files">${searchBox('fileFilter', '按文件名筛选', s.filter)}</div>
    <div class="previews scroll" data-keep="previews-${s.space}">${filePreviews()}</div>`
}

inputHandlers.fileFilter = value => {
  s.filter = value
  $('.previews').innerHTML = filePreviews()
}
actions.resetFiles = () => { s.filter = ''; render() }
actions.branch = id => {
  if (!s.branches.delete(+id)) s.branches.add(+id)
  render()
}
actions.folder = id => { s.folder = +id; s.filter = ''; render() }
actions.doc = id => {
  if (+id === s.doc && !s.list && s.module === 'knowledge' && !s.scene) {
    if (s.panel || s.focus) { s.panel = ''; s.focus = false; render() }
    return
  }
  go('knowledge', false, () => {
    const doc = one(db.docs, id)
    if (s.space !== doc.space || (s.folder && doc.parent !== s.folder && doc.id !== s.folder)) s.folder = 0
    Object.assign(s, { doc: doc.id, space: doc.space, filter: '' })
    ancestors(doc).forEach(parent => s.branches.add(parent.id))
  })
}
actions.spaces = (_, trigger) => menu(trigger, [
  ...db.spaces.map(space => [space.name, 'space:' + space.id, 'knowledge', s.space === space.id]),
  '-', ['新建空间', 'newSpace', 'add']
], '切换知识空间')
actions.space = id => go('knowledge', ui.small, () => {
  Object.assign(s, { space: +id, doc: db.docs.find(doc => doc.space === +id)?.id || 0, folder: 0, filter: '' })
})
actions.spaceMenu = (_, trigger) => menu(trigger, [
  ['新建文档', 'newDoc', 'add'], ['添加示例图片', 'addPhoto', 'image'],
  ['空间设置', 'spaceSettings', 'settings'], ['新建空间', 'newSpace', 'knowledge'],
  ['刷新文件列表', 'reloadFiles', 'reload']
], '空间操作')
actions.reloadFiles = () => { s.filter = ''; s.folder = 0; render(); tell('示例文件列表已刷新') }
actions.newSpace = () => guard(() => singleInput('新建知识空间', '空间名称', '', name => {
  const id = nextId(db.spaces)
  db.spaces.push({ id, name })
  s.editing = null
  actions.space(id)
}, name => db.spaces.some(space => space.name === name) && '已有同名空间'))
actions.spaceSettings = () => {
  const space = one(db.spaces, s.space)
  editForm({
    title: '空间设置', draft: { ...space },
    tabs: [
      ['基本信息', d => field('空间名称', 'name', d.name)],
      ['Agent 规则', d => field('整理说明', 'rule', d.rule, 'textarea', '仅保存在本次演示中。')]
    ],
    check: d => (!d.name.trim() || db.spaces.some(x => x !== space && x.name === d.name.trim())) &&
      [0, 'name', '请填写不重复的空间名称'],
    save: d => { Object.assign(space, d, { name: d.name.trim() }); render(); tell('已更新示例空间') }
  })
}
function addFile(name, parent, body) {
  const id = nextId(db.docs)
  db.docs.push({ id, space: s.space, name, parent, body, notes: [], versions: [] })
  s.editing = null
  actions.doc(id)
}
actions.addPhoto = () => guard(() => {
  const name = '示例插图-' + nextId(db.docs) + '.webp'
  addFile(name, 0, '')
})
actions.newDoc = () => guard(() => {
  const parents = spaceFiles().filter(d => !isPhoto(d) && !d.sample)
  editForm({
    title: '新建文档', draft: { name: '', parent: s.folder || currentFile()?.parent || 0, text: '' },
    tabs: [
      ['名称与位置', d => field('文件名', 'name', d.name, 'text', '自动补全 .md 扩展名。') +
        field('保存到', 'parent', d.parent, [[0, '空间根目录'], ...parents.map(doc => [doc.id, doc.name])])],
      ['正文', d => field('Markdown 内容', 'text', d.text, 'textarea', '新文档会以文件名作为一级标题。')]
    ],
    check: d => {
      const title = shortName(d.name.trim()).trim()
      if (!title || /[\\/]/.test(title)) return [0, 'name', '请填写不含路径分隔符的文件名']
      if (spaceFiles().some(f => f.parent === +d.parent && f.name === title + '.md')) return [0, 'name', '该位置已有同名文件']
    },
    save: d => {
      const title = shortName(d.name.trim()).trim()
      addFile(title + '.md', +d.parent, '# ' + title + '\n\n' + d.text)
      s.mode = 'edit'
      render()
    }
  })
})
// 仅识别样例使用的 Markdown 子集。原始 HTML、外部图片和链接均不执行。
function inlineText(line) {
  return esc(line).replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
    .replace(/`([^`\n]+)`/g, '<code>$1</code>')
}
function article(text, numbered = false) {
  const lines = text.split(/\r?\n/)
  let part = 0
  const html = []
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i]
    if (!line.trim()) continue
    const heading = line.match(/^(#{1,3})\s+(.+)/)
    const img = line.match(/^!\[([^\]]*)\]\(溪谷\.webp\)$/)
    const step = line.match(/^- \[([ xX])\] (.+)/)
    if (heading) {
      const tag = 'h' + heading[1].length
      html.push(`<${tag}${numbered ? ` data-heading="${part++}"` : ''}>${inlineText(heading[2])}</${tag}>`)
    } else if (img) {
      html.push(`<img class="valley" src="${art}" width="2172" height="724" alt="${esc(img[1])}">`)
    } else if (line.startsWith('|') && /^\|\s*[:-]+/.test(lines[i + 1])) {
      const cells = row => row.trim().replace(/^\||\|$/g, '').split('|').map(col => inlineText(col.trim()))
      const header = cells(line).map(label => `<th scope="col">${label}</th>`).join('')
      const rows = []
      ++i
      while (lines[i + 1]?.startsWith('|')) {
        rows.push(`<tr>${cells(lines[++i]).map(col => `<td>${col}</td>`).join('')}</tr>`)
      }
      html.push(`<div class="read-table" tabindex="0" role="region" aria-label="文档表格"><table><thead><tr>${header}</tr></thead><tbody>${rows.join('')}</tbody></table></div>`)
    } else if (step) {
      const done = step[1] !== ' '
      html.push(`<p class="checkline"><span class="check-square${done ? ' checked' : ''}" role="img" aria-label="${done ? '已完成' : '待办'}">${done ? icon('check', 14) : ''}</span>${inlineText(step[2])}</p>`)
    } else html.push(`<p>${inlineText(line)}</p>`)
  }
  return html.join('') || '<p class="muted">这篇文档还没有正文。</p>'
}

function sourceText(doc) {
  return s.revision >= 0 ? doc.versions[s.revision].text : s.editing ?? doc.body
}

function documentPath(doc) {
  const current = crumb(doc.name, 'panel:info')
  if (s.focus || ui.medium) return current
  const chain = ancestors(doc)
  return trail(crumb(one(db.spaces, doc.space).name, 'spaces'),
    ...chain.slice(-1).map(parent => crumb(shortName(parent.name), 'doc:' + parent.id)), current)
}

function readerTools(doc) {
  const reading = s.mode === 'preview'
  const photo = isPhoto(doc)
  const extra = tool('dots', '文档操作', 'docMenu', '', 20)
  const switchFocus = tool(s.focus ? 'exit' : 'full', s.focus ? '退出专注' : '专注阅读', 'focus')
  const share = button('分享', 'share', 'share')
  const save = primary('保存', 'saveDoc', ui.small ? '' : 'save')
  const edit = primary('编辑', 'mode:edit', ui.small ? '' : 'edit')
  const notes = tool('note', '批注', 'panel:notes', s.panel === 'notes' ? 'active' : '')
  if (s.revision >= 0) return button('返回当前版本', 'current') + extra
  if (s.focus) return switchFocus + extra
  if (photo) return (ui.small ? '' : switchFocus) + tool('download', '下载示例图片', 'download') + extra
  if (ui.small) {
    if (!reading) return tool('eye', '返回阅读', 'mode:preview') + save + extra
    return (dirty() ? save : notes) + edit + extra
  }
  const modes = switches('mode', [['edit', '源码', 'code'], ['split', '并排', 'split'], ['preview', '预览', 'eye']], s.mode, '文档模式')
  if (!reading) return modes + save + extra
  if (dirty()) return button('继续编辑', 'mode:edit', 'edit') + save + extra
  const more = !ui.medium ? notes + tool('history', '版本历史', 'panel:history', s.panel === 'history' ? 'active' : '') : ''
  return more + (ui.medium ? '' : '<span class="separator"></span>') + share + edit + extra
}

function docMain() {
  const doc = currentFile()
  if (!doc) return header(`<h1>${esc(one(db.spaces, s.space).name)}</h1>`, reviewButton(true)) +
    empty('这个空间还没有文档', primary('新建文档', 'newDoc', 'add'), 'knowledge')
  if (doc.sample) return resourceMain(doc)
  const photo = isPhoto(doc)
  const showPanel = s.panel && !ui.small && !ui.medium
  const split = s.mode === 'split' && !ui.small
  const preview = s.mode === 'preview' || split
  const edit = !preview || split
  const text = sourceText(doc)
  const title = ui.small
    ? btn(`<span class="truncate">${esc(shortName(doc.name))}</span>${icon('down', 14)}`, 'panel:info', 'phone-title', doc.name)
    : documentPath(doc)
  const history = s.revision >= 0
  const info = history
    ? `<div class="revision-tip notice">${esc(doc.versions[s.revision].label)} · 历史版本，只读${button('恢复版本', 'restoreDoc', '', 'small outline')}</div>`
    : ''
  const previewText = history ? text : doc.body
  const reading = photo ? `<figure class="photo"><img src="${art}" alt="秋日的溪谷与木桥"><figcaption>${esc(doc.name)}</figcaption></figure>`
    : `<article class="paper${s.wide ? ' paper-wide' : ''}">${article(previewText, true)}</article>`
  const error = s.failed ? `<div class="revision-tip error-text" role="alert"><span>保存失败，草稿已保留。请重试。</span>${button('重试', 'saveDoc', 'reload', 'small outline')}</div>` : ''
  return header(title, readerTools(doc), !s.focus, 'reader-head') + info + error +
    `<div class="reading-layout${split ? ' split' : ''}">
      ${edit ? `<div class="source-pane">
        <textarea spellcheck="false" aria-label="Markdown 源码" data-input="source" data-keep="edit-${doc.id}">${esc(text)}</textarea>
        <div class="source-foot"><span>Markdown</span><span id="docState">${saveState()}</span></div>
      </div>` : ''}
      ${preview ? `<section class="reading${s.dark ? ' night' : ''}" aria-label="文档预览">
        <div class="draft-tip" ${dirty() ? '' : 'hidden'}>预览显示已保存的版本，保存后更新。</div>
        <div class="scroller scroll" tabindex="0" role="region" aria-label="正文" data-keep="read-${doc.id}-${s.revision}">${reading}</div>
      </section>` : ''}
      ${showPanel ? docPanel(doc) : ''}
    </div>`
}

function saveState() {
  return dirty() ? '有未保存的修改' : s.offline && s.queued ? '已保存到本机示例' : '已保存'
}
inputHandlers.source = value => {
  s.editing = value
  $('#docState').textContent = saveState()
  const tip = $('.draft-tip')
  if (tip) tip.hidden = !dirty()
}

actions.docMenu = (_, trigger) => {
  const doc = currentFile()
  const editable = !isPhoto(doc) && s.revision < 0
  menu(trigger, [
    editable && s.mode !== 'preview' && ['返回阅读', 'mode:preview', 'eye'],
    editable && s.mode !== 'edit' && ['编辑源码', 'mode:edit', 'code'],
    editable && !ui.small && s.mode !== 'split' && ['并排编辑', 'mode:split', 'split'],
    ['文档信息', 'panel:info', 'info'],
    editable && ['本文目录', 'panel:outline', 'list'],
    editable && ['批注', 'panel:notes', 'note'],
    !isPhoto(doc) && ['版本历史', 'panel:history', 'history'],
    '-',
    [s.focus ? '退出专注' : '专注阅读', 'focus', s.focus ? 'exit' : 'full'],
    [s.dark ? '浅色预览' : '深色预览', 'dark', s.dark ? 'sun' : 'moon'],
    !ui.small && !isPhoto(doc) && [s.wide ? '标准宽度' : '加宽正文', 'wide', 'wide'],
    '-',
    editable && ['新建关联任务', 'fromDoc', 'tasks'],
    editable && ['分享', 'share', 'share'],
    s.device === 'desktop' && [s.offline ? '离线 · 待同步 ' + s.queued + ' 项' : '已同步', 'sync', s.offline ? 'offline' : 'cloud'],
    ['下载示例文件', 'download', 'download'],
    dirty() && ['放弃修改', 'discard', 'reload', null, 'red'],
    ['布局对比与演示', 'review', 'compare']
  ], '文档操作')
}

actions.mode = mode => {
  Object.assign(s, { mode, revision: -1, panel: '', focus: false })
  render()
  if (mode !== 'preview') $('.source-pane textarea')?.focus()
}
actions.focus = () => {
  s.focus = !s.focus
  s.panel = ''
  if (s.focus) s.mode = 'preview'
  render()
}
actions.dark = () => { s.dark = !s.dark; if (s.mode === 'edit') s.mode = 'preview'; render() }
actions.wide = () => { s.wide = !s.wide; if (s.mode === 'edit') s.mode = 'preview'; render() }
actions.discard = () => guard(() => { s.failed = false; s.editing = null; actions.mode('preview') })
function revise(doc, text) {
  doc.versions.unshift({ label: '本次演示 · 上一版', text: doc.body })
  doc.body = text
  if (s.offline) ++s.queued
}
actions.saveDoc = () => {
  s.failed = false
  const textarea = $('.source-pane textarea')
  const caret = textarea?.selectionStart
  if (dirty()) revise(currentFile(), s.editing)
  s.editing = null
  render()
  if (caret != null) {
    const editor = $('.source-pane textarea')
    editor.focus({ preventScroll: true })
    editor.setSelectionRange(caret, caret)
  }
  tell(s.offline ? `已保存到本机示例，待同步 ${s.queued} 项` : '已保存在本次演示中')
}
actions.download = () => {
  const doc = currentFile()
  const a = document.createElement('a')
  a.download = doc.name
  a.href = isPhoto(doc) ? art : URL.createObjectURL(new Blob([s.revision < 0 ? doc.body : sourceText(doc)], { type: 'text/plain' }))
  a.click()
  if (!isPhoto(doc)) setTimeout(() => URL.revokeObjectURL(a.href), 1000)
}
const panels = { info: '文档信息', outline: '本文目录', notes: '批注', history: '版本历史' }
function panelContent(key, doc) {
  if (key === 'outline') {
    const heads = [...doc.body.matchAll(/^(#{1,3}) (.+)/gm)]
    return heads.map(([, level, title], i) =>
      btn(esc(title), 'jump:' + i, 'outline-item level-' + level.length)).join('') || empty('没有可定位的标题', '', 'list')
  }
  if (key === 'history') {
    return `<div class="revisions">${['当前版本', ...doc.versions.map(v => v.label)].map((label, i) => {
      const prior = doc.versions[i - 1]?.text
      const snippet = prior === undefined ? '最近保存' : `${Array.from(prior).length} 字符`
      return btn(`${icon(i ? 'clock' : 'file', 17)}<span class="entry-text"><strong>${esc(label)}</strong><small>${snippet}</small></span>`,
        i ? 'version:' + (i - 1) : 'current', 'result', '', selected(s.revision === i - 1))
    }).join('')}</div>` + versionDiff(doc)
  }
  if (key === 'notes') {
    return `<div class="note-list">${doc.notes.map((note, i) => `<section class="note-block">
      <blockquote>${esc(note.quote)}</blockquote><p>${esc(note.text)}</p>
      <div class="row">${tags(note.done ? '已解决' : '待处理', note.done ? '' : 'pine')}
      ${button(note.done ? '重新打开' : '标为解决', 'resolve:' + i, '', 'text-button small')}</div></section>`).join('')}
      ${doc.notes.length ? '' : '<p class="muted">还没有批注。</p>'}
      ${button('添加批注', 'addNote', 'add')}</div>`
  }
  const related = db.tasks.filter(task => task.doc === doc.id)
  return `<dl>${infoRow('文件名', doc.name)}${infoRow('位置', [one(db.spaces, doc.space).name,
    ...ancestors(doc).map(d => d.name)].join(' / '))}
    ${infoRow('类型', doc.sample || (isPhoto(doc) ? 'WebP' : 'Markdown'))}
    ${!isPhoto(doc) ? infoRow('正文索引', '已索引') + infoRow('版本', doc.versions.length + 1) : ''}
    ${infoRow('保存状态', saveState())}</dl>
    ${!isPhoto(doc) ? `<section class="relations">${titleBar('摘要与标签', tool('edit', '编辑摘要与标签', 'metadata'))}
      <p>${esc(doc.summary || excerpt(doc))}</p>
      <div class="doc-tags">${(doc.tags || []).map((tag, index) => s.offline ? tags('#' + tag) :
        button('#' + tag, 'tagSearch:' + index, '', 'small text-button')).join('')}</div></section>` : ''}
    ${!isPhoto(doc) ? `<section class="relations">${titleBar('关联任务', tool('add', '新建关联任务', 'fromDoc'))}
      ${related.map(task => btn(icon('tasks', 16) + esc(task.title), 'task:' + task.id, 'outline-item')).join('') ||
        '<p class="muted">暂无关联任务。</p>'}</section>` : ''}`
}
function versionDiff(doc) {
  if (s.revision < 0) return ''
  const lines = text => text.split('\n').filter(Boolean)
  const before = lines(doc.versions[s.revision].text)
  const after = lines(doc.body)
  const diffs = (first, second, tag) => first.filter(line => !second.includes(line))
    .map(line => `<${tag}>${esc(line)}</${tag}>`).join('')
  return `<section class="diff"><h3>从历史版本到当前版本</h3>
    ${diffs(before, after, 'del')}${diffs(after, before, 'ins')}</section>`
}
function docPanel(doc) {
  return `<aside class="document-panel scroll" aria-label="${panels[s.panel]}">
    ${titleBar(panels[s.panel], tool('close', '关闭面板', 'closePanel'))}
    ${panelContent(s.panel, doc)}
  </aside>`
}
actions.tagSearch = index => {
  closeLayer()
  actions.search('#' + currentFile().tags[index])
}
actions.metadata = () => {
  const doc = currentFile()
  editForm({
    title: '编辑摘要与标签',
    draft: { summary: doc.summary || '', tags: (doc.tags || []).join('，') },
    tabs: [
      ['摘要', d => field('手动摘要', 'summary', d.summary, 'textarea', '留空时使用正文摘录。')],
      ['标签', d => field('标签', 'tags', d.tags, 'text', '多个标签用逗号分隔。')]
    ],
    save: d => {
      doc.summary = d.summary.trim()
      doc.tags = [...new Set(d.tags.split(/[,，]/).map(t => t.trim()).filter(Boolean))]
      render()
      if (ui.small || ui.medium) actions.panel('info')
    }
  })
}
actions.panel = key => {
  if (ui.small || ui.medium) {
    openLayer({ title: panels[key], type: 'drawer', body: () => panelContent(key, currentFile()) })
  } else {
    s.panel = s.panel === key ? '' : key
    if (s.panel) s.focus = false
    render()
  }
}
actions.closePanel = () => { s.panel = ''; render() }
actions.jump = index => {
  closeLayer()
  if (s.mode === 'edit') actions.mode('preview')
  $(`[data-heading="${index}"]`, root)?.scrollIntoView({ block: 'start' })
}
actions.resolve = index => {
  const note = currentFile().notes[index]
  note.done = !note.done
  if (ui.layer) drawLayer()
  else render()
}
// 点击工具栏会清除浏览器选区。在点按与键盘选取结束时暂存引用片段。
function rememberQuote(event) {
  if (s.scene || !event.target.closest?.('.paper, .route-card')) return
  const picked = document.getSelection()
  const source = event.target.closest('.paper, .route-card')
  ui.quote = source.contains(picked.anchorNode) && source.contains(picked.focusNode)
    ? picked.toString().trim().slice(0, 120) : ''
}
root.addEventListener('pointerup', rememberQuote)
root.addEventListener('keyup', rememberQuote)
actions.addNote = () => {
  const doc = currentFile()
  const quote = ui.quote || ''
  ui.quote = ''
  editForm({
    title: '添加批注', draft: { quote: quote || shortName(doc.name), text: '' },
    tabs: [['批注', d => field('引用', 'quote', d.quote) + field('批注内容', 'text', d.text, 'textarea')]],
    check: d => !d.text.trim() && [0, 'text', '请填写批注内容'],
    save: d => {
      doc.notes.push({ ...d, done: false })
      if (ui.small || ui.medium) actions.panel('notes')
      else render()
    }
  })
}
actions.version = index => {
  closeLayer()
  guard(() => {
    Object.assign(s, { revision: +index, editing: null, mode: 'preview', panel: 'history' })
    render()
  })
}
actions.current = () => {
  closeLayer()
  Object.assign(s, { revision: -1, mode: 'preview' })
  render()
}
actions.restoreDoc = () => confirmAction('恢复历史版本', '当前正文会保留在版本历史中，可以再次恢复。', '恢复版本', () => {
  const doc = currentFile()
  revise(doc, doc.versions[s.revision].text)
  actions.current()
  tell('已恢复示例文档')
})
views.knowledge = { side: knowledgeSide, middle: fileList, main: docMain }
// 样张用于评审预览外壳与操作。只产生固定标记，不载入或执行任何外部文件。
function resourceMain(doc) {
  const pdf = doc.sample === 'PDF'
  const title = ui.small ? `<h1>${esc(doc.name)}</h1>` : documentPath(doc)
  const buttons = (pdf ? '' : tool('note', '批注', 'panel:notes')) +
    tool(s.focus ? 'exit' : 'full', s.focus ? '退出专注' : '专注阅读', 'focus') + reviewButton(true)
  const controls = pdf ?
    `<div class="row">${tool('left', '上一页', 'sheet:1', '', 18, s.page === 1 ? 'disabled' : '')}
      <span>${s.page} / 2</span>${tool('right', '下一页', 'sheet:2', '', 18, s.page === 2 ? 'disabled' : '')}</div>
      ${button(s.scale === 100 ? '放大' : '适合宽度', 'zoom', 'wide', 'small outline')}` :
    switches('interactive', [['card', '交互预览'], ['annotate', '文档批注视图']], s.interactive ? 'card' : 'annotate', 'HTML 预览视图')
  const top = header(title, buttons, !s.focus)
  return top + `<div class="reading-layout">
    <section class="resource"><div class="resource-bar">${controls}</div>
    <div class="resource-pages scroll" tabindex="0" role="region" aria-label="文件样张" data-keep="sample-${doc.id}-${s.page}">
      ${pdf ? pdfSample() : htmlSample()}
    </div></section>
    ${s.panel && !ui.small && !ui.medium ? docPanel(doc) : ''}
    </div>`
}

function htmlSample() {
  const rows = [['溪谷入口 → 木桥', '2.4 km'], ['木桥 → 松林', '4.6 km'], ['松林 → 溪谷入口', '5.8 km']]
  return `<section class="route-card">
    <img src="${art}" alt="溪谷与木桥">
    <div><p>山野手记　/　步道手卡</p><h2>溪谷环线</h2>
      <div class="row">${tags('12.8 km', 'pine')}${tags('爬升 620 m', 'pine')}</div>
      ${rows.map(([name, dist]) => `<div class="route-step"><span>${name}</span><strong>${dist}</strong></div>`).join('')}
      ${s.interactive ? `<details><summary>展开行前清单</summary>离线地图、水壶、头灯、薄外套</details>`
        : button('添加批注', 'addNote', 'note')}
    </div>
  </section>`
}
function pdfSample() {
  return `<article class="leaflet${s.scale === 100 ? '' : ' enlarged'}">
    <div class="imprint">山野手记　/　秋季折页<span>0${s.page}</span></div>
    ${s.page === 1 ? `<h2>沿溪入山</h2><p>从木桥到松林，12.8 公里的秋日环线。</p>
        <img src="${art}" alt="溪谷风景">` :
    `<h2>行前清单</h2><h3>01　路线</h3><p>保存离线地图，确认返程车次。</p>
      <h3>02　随身物品</h3><p>水壶、头灯、薄外套。</p>
      <h3>03　笔记</h3><p>比对木桥位置，在手记中补充溪谷的水源。</p>`}
  </article>`
}
actions.sheet = index => { s.page = +index; render() }
actions.zoom = () => { s.scale = s.scale === 100 ? 145 : 100; render() }
actions.interactive = key => {
  s.interactive = key === 'card'
  s.panel = !ui.small && !ui.medium && !s.interactive ? 'notes' : ''
  render()
}
