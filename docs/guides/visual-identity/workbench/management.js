// 此文件里的站点、分享、设备与凭据只表示界面状态。无网络、无真实地址或密钥。
const visibility = ['私有', '短链接', '直接公开']
const accessIcon = ['lock', 'link', 'globe']
const accessHelp = ['仅所有者可以查看。', '持有短链接的访客可以查看。', '访客可以直接打开站点。']
const scopeNames = ['仅当前页面', '当前页面和子页面', '整个知识空间']
const scopeDuration = ['1 天', '7 天', '30 天', '长期有效']

function siteSide() {
  return `<div class="side-heading"><h2>我的站点</h2>${tool('add', '新建站点', 'newSite', 'dense')}</div>
    <div class="side-scroll" data-keep="site-list">${db.sites.map(site => btn(
      `${icon('sites', 17)}<span class="truncate">${esc(site.title)}</span>${icon(accessIcon[site.access], 14)}`,
      'site:' + site.id, 'context-row site-link', site.title + ' · ' + visibility[site.access], selected(site.id === s.site)
    )).join('')}</div>`
}

function sitePage(site, version) {
  const caption = version.id === 1 ? '秋季小册初稿' : '12.8 公里　·　爬升 620 米　·　5 小时 20 分'
  return `<article class="published">
    <div class="imprint"><span>${esc(site.title)}</span><span>秋季步道小册　/　第三辑</span></div>
    <figure><img src="${art}" alt="松林与金色落叶松之间的溪流" width="2172" height="724"></figure>
    <h1>溪谷环线</h1>
    <p class="caption">${caption}</p>
    <p>十月末，山谷里最后一片落叶松变成了金色。我们沿着溪水往北走，在第二道弯看见一座小石堆。</p>
    ${version.id >= 3 ? '<h2>沿途记录</h2><p>木桥下的水很浅，可以看见石头上的青苔。过桥后沿右岸走，山坡背阴处还有薄霜。</p>' : ''}
  </article>`
}

function siteMain() {
  const site = currentSite()
  const version = one(site.versions, s.siteVersion || site.active)
  const past = version && version.id !== site.active
  const controls = (ui.small ? tool('add', '上传与发布', 'publish', 'compact-add', 22) :
    button('站点设置', 'siteEdit', 'settings') + primary('上传与发布', 'publish', 'upload')) +
    tool('dots', '站点操作', 'siteMenu')
  const title = `<h1 title="${esc(site.title)}">${esc(site.title)}</h1>${btn(
    icon(accessIcon[site.access], 14) + visibility[site.access], 'access', 'access', '可见性 · ' + visibility[site.access])}`
  const top = header(title, controls)
  if (!version) return top + empty('还没有发布版本', `<p>选择一份示例 HTML 或 ZIP，预览发布后的站点。</p>${primary('上传与发布', 'publish', 'upload')}`, 'sites')
  const preview = `<div class="site-preview"><div class="preview-label">
    <span>${past ? '历史版本预览' : '站点预览'}　v${version.id}</span>
    ${button('独立预览', 'previewSite', 'open', 'small text-button')}</div>
    <div class="web-frame scroll" tabindex="0" role="region" aria-label="预览站点正文" data-keep="version-${site.id}-${version.id}">${sitePage(site, version)}</div>
  </div>`
  const list = site.versions.map(v => btn(
    `<span class="version-heading"><strong>v${v.id}　${esc(v.name)}</strong>${v.id === site.active ? tags('当前', 'pine') : ''}</span>
     <small>${esc(v.date)}　·　${esc(v.file)}</small>`,
    'siteVersion:' + v.id, 'version-entry', '', pressed(v.id === version.id)
  )).join('')
  const project = one(db.projects, site.project)
  return top + `<div class="site-work scroll" data-keep="site-${site.id}">
    ${preview}
    <aside class="versions">
      ${titleBar('发布记录', `<small>${site.versions.length} 个版本</small>`)}
      <div class="releases">${list}</div>
      ${past ? `<div class="past-actions">${button('返回当前', 'siteVersion:0')}${button('回滚到 v' + version.id, 'rollback', 'history')}</div>` : ''}
      <section class="site-meta"><h2>访问与关联</h2>
        ${btn(`${icon(accessIcon[site.access], 16)}<span>${visibility[site.access]}</span>${icon('right', 15)}`, 'access', 'access-row')}
        ${project ? btn(`${icon('tasks', 16)}<span class="truncate">${esc(project.name)}</span>${icon('right', 15)}`,
          'siteProject:' + project.id, 'access-row') : ''}
        <small>${accessHelp[site.access]}本稿不发布真实内容。</small>
      </section>
    </aside></div>`
}

actions.site = id => go('sites', false, () => { s.site = +id; s.siteVersion = 0 })
actions.siteProject = id => go('tasks', false, () => { s.project = +id; s.taskPage = 'tasks'; clearTaskFilters() })
actions.siteMenu = (_, trigger) => menu(trigger, [
  ['站点设置', 'siteEdit', 'settings'], ['新建站点', 'newSite', 'add'],
  ['可见性', 'access', 'lock'], ['布局对比与演示', 'review', 'compare']
], '站点操作')
actions.siteVersion = id => {
  s.siteVersion = +id
  render()
  if (ui.small) $('.site-work').scrollTop = 0
}
actions.previewSite = () => { s.scene = 'website'; render() }
actions.rollback = () => {
  const site = currentSite()
  const next = s.siteVersion
  confirmAction('回滚到 v' + next, '当前示例版本 v' + site.active + ' 将保留在发布记录中。访问范围不变。', '确认回滚', () => {
    site.active = next
    actions.siteVersion(0)
    tell('已切换到示例版本 v' + next)
  })
}
function siteForm(site, tab = 0) {
  const draft = site ? { ...site } : { title: '', project: 0, access: 0, rule: '' }
  editForm({
    title: site ? '站点设置' : '新建站点', tab, draft,
    tabs: [
      ['基本信息', d => field('站点名称', 'title', d.title) +
        field('关联项目', 'project', d.project, [[0, '未关联'], ...db.projects.map(p => [p.id, p.name])])],
      ['可见性', d => field('访问方式', 'access', d.access, visibility.map((name, i) => [i, name])) +
        `<p id="accessHelp" class="hint">${accessHelp[d.access]}仅作界面演示，不会对外发布。</p>`],
      ['Agent 规则', d => field('站点规则', 'rule', d.rule, 'textarea', '示例规则不会发送至任何服务。')]
    ],
    change: (key, d) => {
      if (key === 'access') $('#accessHelp').textContent = accessHelp[d.access] + '仅作界面演示，不会对外发布。'
    },
    check: d => !d.title.trim() && [0, 'title', '请填写站点名称'],
    save: d => {
      const value = { ...d, access: +d.access, project: +d.project, title: d.title.trim() }
      if (site) { Object.assign(site, value); render() }
      else {
        const id = nextId(db.sites)
        db.sites.push({ ...value, active: 0, versions: [], id })
        actions.site(id)
      }
      tell('示例站点已保存，未更改任何实际权限')
    }
  })
}
actions.newSite = () => siteForm(null)
actions.siteEdit = () => siteForm(currentSite())
actions.access = () => siteForm(currentSite(), 1)
actions.publish = () => {
  const site = currentSite()
  editForm({
    title: '上传与发布', draft: { file: 'trails.zip', name: '' }, submit: '模拟发布',
    tabs: [
      ['选择文件', d => field('示例文件', 'file', d.file, ['trails.zip', 'index.html'],
        '使用内置样例，不读取本机文件。')],
      ['版本信息', d => field('发布说明', 'name', d.name) + `<p class="hint">访问方式为${visibility[site.access]}。仅在交互稿中创建一个示例版本。</p>`]
    ],
    check: d => !d.name.trim() && [1, 'name', '请填写本次发布说明'],
    save: d => {
      const id = nextId(site.versions)
      site.versions.unshift({ ...d, id, date: '本次演示' })
      site.active = id
      actions.siteVersion(0)
      tell('已模拟发布 v' + id)
    }
  })
}
views.sites = { side: siteSide, main: siteMain }
// 分享结构始终从指定页面或空间计算。访问码只模拟是否存在，不接受输入。
function shareFiles(link) {
  const first = one(db.docs, link.doc)
  if (+link.scope === 2) return db.docs.filter(d => d.space === first.space && !isPhoto(d) && !d.sample)
  if (+link.scope === 0) return [first]
  return [first, ...db.docs.filter(d => !isPhoto(d) && ancestors(d).includes(first))]
}
function shareForm(link) {
  const doc = link ? one(db.docs, link.doc) : currentFile()
  editForm({
    title: link ? '管理分享' : '分享文档', submit: link ? '保存' : '创建示例分享',
    draft: link ? { ...link } : { doc: doc.id, scope: 0, ttl: 1, gate: 0, paused: false },
    tabs: [
      ['分享范围', d => field('内容', 'scope', d.scope, scopeNames.map((v, i) => [i, v])) +
        `<p id="shareCount" class="hint">${esc(doc.name)} · ${shareFiles(d).length} 篇文档，访客只读。</p>`],
      ['有效期与访问', d => field('有效期', 'ttl', d.ttl, scopeDuration.map((v, i) => [i, v])) +
        field('访问码', 'gate', d.gate, [[0, '无需访问码'], [1, '演示访问码验证']], '仅模拟访问过程，无需输入或保存真实访问码。')]
    ],
    hint: '不会生成真实链接',
    change: (key, draft) => {
      if (key === 'scope') $('#shareCount').textContent = doc.name + ' · ' + shareFiles(draft).length + ' 篇文档，访客只读。'
    },
    save: d => {
      const item = { ...d, id: link?.id || nextId(db.shares), ttl: +d.ttl, gate: +d.gate, scope: +d.scope }
      if (link) { Object.assign(link, item); render(); tell('示例分享设置已更新') }
      else {
        db.shares.push(item)
        openLayer({
          title: '示例分享已创建',
          body: `<p>${esc(doc.name)} · ${scopeNames[item.scope]}</p>
            <dl>${infoRow('有效期', scopeDuration[item.ttl])}${infoRow('访问验证', item.gate ? '模拟访问码' : '无需访问码')}</dl>
            <p class="hint">可在设置的「分享链接」中暂停或移除此项。当前没有对外分享任何资料。</p>`,
          footer: button('完成', 'close') + primary('访客预览', 'visit:' + item.id, 'eye')
        })
      }
    }
  })
}
actions.share = () => shareForm(null)
actions.shareEdit = id => shareForm(one(db.shares, id))
actions.pauseLink = id => {
  const link = one(db.shares, id)
  link.paused = !link.paused
  render()
}
actions.visit = id => {
  closeLayer()
  const share = one(db.shares, id)
  s.visitor = { ...share, source: share.doc }
  s.scene = 'share'
  render()
}
actions.visitFile = id => {
  if (!shareFiles(s.visitor).some(d => d.id === +id)) return
  s.visitor.source = +id
  render()
}
actions.unlock = () => { s.visitor.gate = false; render() }
actions.endScene = () => {
  s.scene = ''
  if (ui.small && s.module === 'settings' && s.pref === 'connect') s.list = true
  render()
}

function visitorPage() {
  const share = s.visitor
  if (share.paused) return empty('此分享已暂停', '', 'pause')
  if (share.gate) return empty('这份分享需要访问码',
    '<p>交互稿使用模拟验证，无需填写任何凭据。</p>' + primary('模拟验证', 'unlock'), 'lock')
  const pages = shareFiles(share)
  const doc = one(pages, share.source)
  const navigation = pages.length > 1
    ? `<div class="share-index">${pages.map(item => btn(esc(item.name), 'visitFile:' + item.id,
      'visit-file truncate', item.name, selected(item.id === doc.id))).join('')}</div>` : ''
  return `<div class="public-head">${brand}${tags('只读', 'pine')}<span class="truncate">${scopeNames[share.scope]}</span></div>
    <div class="visitor-layout">${navigation}<section class="reading">
    <div class="scroll scroller" tabindex="0" role="region" aria-label="只读正文"><article class="paper">${article(doc.body)}</article></div>
    </section></div>`
}

function specialScene() {
  const labels = { unpaired: '未配对引导', share: '访客视角', website: '站点预览' }
  let content
  if (s.scene === 'share') content = visitorPage()
  else if (s.scene === 'website') {
    const site = currentSite()
    content = `<div class="public-site scroll" tabindex="0" role="region" aria-label="预览站点正文">${sitePage(site, one(site.versions, s.siteVersion || site.active))}</div>`
  } else content = `<main class="welcome scroll"><section>
    ${brand}<h1>配对此浏览器</h1>
    <p>在已连接的设备上打开「设置」，进入「连接与配对」，为浏览器创建一次性配对链接。</p>
    <p>用此浏览器打开链接，确认后即可连接。</p>
    <details><summary>链接已失效？</summary>请在已连接的设备上重新创建链接。每个链接只能使用一次。</details>
  </section></main>`
  return `<div class="demo-scene">
    <div class="demo-strip"><span>交互稿 · ${labels[s.scene]}</span>${button('返回演示', 'endScene', 'back', 'text-button small')}</div>
    ${content}</div>`
}
const preferences = {
  connect: ['连接与配对', 'link'], clients: ['已配对设备', 'monitor'],
  sessions: ['浏览器会话', 'globe'], credentials: ['MCP 令牌', 'key'],
  shares: ['分享链接', 'share'], rules: ['Agent 规则模板', 'rules']
}
const prefKeys = () => s.device === 'desktop' ? ['shares', 'rules'] : Object.keys(preferences)
function settingsSide() {
  return `<div class="side-heading"><h2>${ui.small ? 'LocalOwner' : '个人设置'}</h2>
    ${tool('dots', '切换演示端', 'settingMenu', 'dense')}</div>
    <div class="side-scroll">
      ${prefKeys().map(key => {
        const [label, image] = preferences[key]
        return btn(`${icon(image, 17)}<span>${label}</span>${ui.small ? icon('right', 15) : ''}`,
          'pref:' + key, 'context-row pref-link', '', selected(s.pref === key && !ui.small))
      }).join('')}
      <hr>${button('退出演示会话', 'unpair', 'logout', 'quiet')}
    </div>`
}

const recordRow = (image, heading, desc, actions = '') => `<div class="record">
  ${icon(image, 20)}<div class="record-text"><h3>${esc(heading)}</h3><small>${esc(desc)}</small></div>
  <div class="record-actions">${actions}</div></div>`
function connectionPage() {
  const lan = !!s.lan
  return `<section class="pref-group">
    ${titleBar('本机连接', tags(lan ? '已模拟启用' : '仅限本机', 'pine'))}
    ${recordRow('monitor', '局域网访问', lan ? '当前为局域网访问演示。' : '当前仅监听本机回环地址。',
      button(lan ? '模拟关闭' : '模拟启用', 'lan'))}
    </section>
    <section class="pref-group">
      ${titleBar('一次性配对', primary('新建配对', 'pair', 'add'))}
      <p>在要连接的设备上打开配对链接，确认后完成连接。演示不会生成链接或密钥。</p>
      ${recordRow('monitor', '桌面客户端与命令行', db.clients.length + ' 台已配对设备', button('查看设备', 'pref:clients', 'right', 'text-button'))}
      ${recordRow('globe', '浏览器', db.sessions.length + ' 个会话', button('查看会话', 'pref:sessions', 'right', 'text-button'))}
      ${button('查看未配对引导', 'unpair', 'eye', 'text-button')}
    </section>`
}
function accountRecords(key) {
  const rows = db[key]
  const head = { clients: '设备', sessions: '会话', credentials: '个人令牌' }[key]
  const action = key === 'credentials' ? primary('新建令牌', 'token', 'add') : primary('新建配对', 'pair', 'add')
  return `<section class="pref-group">
    ${titleBar(head + ' · ' + rows.length, action)}
    ${rows.map((item, i) => recordRow(preferences[key][1], item.name, item.kind || item.access || (item.self ? '本次演示' : '已配对'),
      item.self ? tags('当前', 'pine') : button('撤销', 'revoke:' + i, '', 'red'))).join('') ||
      empty('暂无' + head, '', preferences[key][1])}
    </section>`
}
function rulesPage() {
  return `<section class="pref-group">${titleBar('可用模板', primary('新建模板', 'newRule', 'add'))}
    ${db.rules.map((r, i) => recordRow('rules', r.name, r.text, button('编辑', 'rule:' + i, 'edit') +
      tool('trash', '移除模板', 'revoke:' + i, 'red'))).join('') || empty('还没有规则模板', '', 'rules')}</section>`
}
function sharesPage() {
  return `<section class="pref-group">${titleBar('知识分享 · ' + db.shares.length)}
    ${db.shares.map((v, i) => {
      const preview = v.paused ? '' : tool('eye', '访客预览', 'visit:' + v.id)
      const tools = preview + tool('edit', '管理分享', 'shareEdit:' + v.id) +
        button(v.paused ? '恢复' : '暂停', 'pauseLink:' + v.id, v.paused ? 'play' : 'pause', 'quiet') +
        tool('trash', '移除分享', 'revoke:' + i, 'red')
      const desc = [v.paused ? '已暂停' : '分享中', scopeNames[v.scope], scopeDuration[v.ttl], v.gate ? '模拟访问码' : '无需访问码']
      return recordRow('share', one(db.docs, v.doc).name, desc.join(' · '), tools)
    }).join('') || empty('还没有分享链接', button('前往知识库', 'module:knowledge', 'knowledge'), 'share')}
    </section>`
}
function settingsMain() {
  if (!prefKeys().includes(s.pref)) s.pref = prefKeys()[0]
  const page = { connect: connectionPage, rules: rulesPage, shares: sharesPage }[s.pref]
  const title = `<h1>${preferences[s.pref][0]}</h1>`
  const owner = ui.small ? '' : `<span class="muted">LocalOwner</span>${tags(s.device === 'desktop' ? '桌面端' : '网页端')}`
  return header(title, owner + tool('dots', '设置操作', 'settingMenu')) +
    `<div class="settings-page scroll" data-keep="settings-${s.pref}">
      <div class="preferences">${page ? page() : accountRecords(s.pref)}</div>
    </div>`
}
actions.pref = key => { s.pref = key; s.list = false; render() }
actions.settingMenu = (_, trigger) => menu(trigger, [
  ['网页端设置', 'client:web', 'globe', s.device === 'web'],
  ['桌面端设置', 'client:desktop', 'monitor', s.device === 'desktop'],
  '-', ['未配对引导', 'unpair', 'lock'], ['布局对比与演示', 'review', 'compare']
], '演示环境')
actions.client = key => {
  s.device = key
  if (key === 'web') s.offline = false
  if (!prefKeys().includes(s.pref)) s.pref = prefKeys()[0]
  render()
}
actions.unpair = () => { s.scene = 'unpaired'; render() }
actions.lan = () => confirmAction(s.lan ? '模拟关闭局域网访问' : '模拟启用局域网访问',
  '此操作仅改变当前设计稿的显示，不会改变监听地址或开放端口。', '确认', () => {
    s.lan = !s.lan
    render()
  })
actions.pair = () => {
  const mode = s.pref === 'sessions' ? '浏览器' : '桌面客户端'
  editForm({
    title: '新建一次性配对', draft: { kind: mode, name: '' }, submit: '模拟创建',
    tabs: [['配对目标', d => field('设备类型', 'kind', d.kind, ['桌面客户端', '命令行', '浏览器'])
      + field('示例设备名称（选填）', 'name', d.name, 'text', '此演示不会生成或保存任何一次性密钥。')]],
    save: d => {
      const browser = d.kind === '浏览器'
      const name = d.name.trim() || '示例' + d.kind
      confirmAction('等待设备确认', '模拟在「' + name + '」上确认配对。没有真实链接，实际设备不会被连接。', '模拟确认', () => {
        const key = browser ? 'sessions' : 'clients'
        db[key].push({ name, kind: d.kind })
        actions.pref(key)
        tell('已添加示例设备')
      })
    }
  })
}
actions.token = () => editForm({
  title: '新建 MCP 令牌', draft: { name: '', access: '只读' }, submit: '模拟创建',
  tabs: [
    ['名称', d => field('令牌名称', 'name', d.name, 'text', '仅创建演示条目，不生成令牌。')],
    ['访问范围', d => field('权限', 'access', d.access, ['只读', '读写'])]
  ],
  check: d => !d.name.trim() && [0, 'name', '请填写令牌名称'],
  save: d => { db.credentials.push(d); render() }
})
function ruleEdit(rule) {
  editForm({
    title: rule ? '编辑模板' : '新建模板', draft: rule ? { ...rule } : { name: '', text: '' },
    tabs: [
      ['基本信息', d => field('模板名称', 'name', d.name)],
      ['规则', d => field('规则正文', 'text', d.text, 'textarea')]
    ],
    check: d => !d.name.trim() ? [0, 'name', '请填写模板名称'] : !d.text.trim() && [1, 'text', '请填写规则正文'],
    save: d => { if (rule) Object.assign(rule, d); else db.rules.push(d); render() }
  })
}
actions.newRule = () => ruleEdit(null)
actions.rule = i => ruleEdit(db.rules[i])
actions.revoke = i => {
  const rows = db[s.pref]
  const item = rows[i]
  const verb = ['rules', 'shares'].includes(s.pref) ? '移除' : '撤销'
  confirmAction(verb + '示例条目', '确认' + verb + '「' + (item.name || one(db.docs, item.doc).name) + '」？仅影响本次演示。',
    verb, () => { rows.splice(+i, 1); render(); tell('已' + verb + '示例条目') }, true)
}
actions.sync = () => confirmAction(s.offline ? '模拟恢复连接' : '模拟离线',
  s.offline ? `有 ${s.queued} 项示例修改等待同步。恢复连接将清空演示队列。` : '离线保存的示例会进入待同步队列。所有内容仍仅保留在本页。',
  s.offline ? '模拟同步' : '切换到离线', () => {
    if (s.offline) s.queued = 0
    s.offline = !s.offline
    render()
    tell(s.offline ? '已进入离线演示' : '示例队列已清空')
  })
views.settings = { side: settingsSide, main: settingsMain }
