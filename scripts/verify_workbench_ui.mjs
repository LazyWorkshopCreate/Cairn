import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { once } from 'node:events'

// Only invoked by verify_s4_browser.mjs against the disposable, direct-loopback runtime.
export async function checkWorkbenchUI(browser, origin, { request, button, run, eventually }) {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 }, locale: 'zh-CN' })
  page.setDefaultTimeout(12_000)
  const errors = []
  page.on('pageerror', error => errors.push(error.message))
  try {
    await page.goto(origin + '/knowledge')
    await page.waitForURL(/\/knowledge\/[a-f0-9-]{36}$/)
    const createSpace = name => request(page, '/v1/workspaces', {
      method: 'POST', json: { name: name + ' ' + run, tags: [] }, expected: 201,
    })
    const markdown = (space, path, body) => request(page, files(space) + path, {
      method: 'PUT', body, headers: { 'Content-Type': 'text/markdown', 'If-None-Match': '*' }, expected: 201,
    })
    const first = await createSpace('山野手记')
    const second = await createSpace('步道档案')
    const ui = { page, origin, first, second, request, markdown, button, run, eventually }
    await checkWorkspaceSwitch(ui)
    await checkReusedPath(ui)
    const longNote = await checkAnnotations(ui)
    await checkEditing(ui)
    await checkManifest(ui)
    await checkLayout(browser, { ...ui, longNote }, errors)
    await checkTaskDrafts(ui)
    assert.deepEqual(errors, [])
  } finally {
    await page.context().close()
  }
}

const files = space => '/v1/workspaces/' + space.id + '/files/'
const menuItem = (page, name) => page.getByRole('menuitem', { name, exact: true })
const twoFrames = page => page.evaluate(() => new Promise(resolve =>
  requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))

const browseTrigger = page => page.getByRole('button', { name: /^浏览方式/ })
const workspaceTrigger = page => page.getByRole('button', { name: /^切换工作空间/ })

async function chooseMode(page, name) {
  await browseTrigger(page).first().click()
  await page.getByRole('menuitemradio', { name, exact: true }).first().click()
}

async function checkWorkspaceSwitch({ page, origin, first, second, markdown, request, button }) {
  const removed = await markdown(first, 'Trip.md', '# First')
  await markdown(first, 'Trip.md/Notes.md', '# First notes')
  await markdown(second, 'Trip.md', '# Second')
  const keep = await markdown(second, 'Trip.md/Notes.md', '# Second notes')
  await page.goto(origin + '/knowledge/' + first.id)
  await page.getByText('Trip.md', { exact: true }).first().click({ button: 'right' })
  // Pause the actual 204 at the browser boundary, after the server has processed the delete.
  const cdp = await page.context().newCDPSession(page)
  const target = origin + files(first) + 'nodes/' + removed.id
  await cdp.send('Fetch.enable', { patterns: [{ urlPattern: target, requestStage: 'Response' }] })
  try {
    await menuItem(page, '删除').click()
    const ready = once(cdp, 'Fetch.requestPaused', { signal: AbortSignal.timeout(12_000) })
    await button(page, '确认删除').click()
    const [paused] = await ready
    assert.equal(paused.request.method, 'DELETE')
    assert.equal(paused.responseStatusCode, 204)

    await workspaceTrigger(page).click()
    await menuItem(page, second.name).click()
    await page.waitForURL(origin + '/knowledge/' + second.id)
    await page.locator('.el-tree-node__expand-icon:not(.is-leaf)').first().click()
    await page.getByText('Notes.md', { exact: true }).first().click()
    await button(page, '编辑').click()
    const editor = page.locator('.cm-content')
    await editor.click()
    await page.keyboard.press('Control+End')
    await page.keyboard.insertText(' Fresh input')
    const finished = page.waitForResponse(target)
    await cdp.send('Fetch.continueRequest', { requestId: paused.requestId })
    await finished
    await twoFrames(page)
    assert(page.url().includes(second.id + '/file/' + keep.id))
    assert.match(await editor.innerText(), /Second notes Fresh input/)
    await button(page, '保存').click()
    await page.getByText('已保存。预览和索引将使用新版本。', { exact: true }).waitFor()
    assert.match(await request(page, files(second) + 'nodes/' + keep.id + '/content'), /Second notes Fresh input/)
    console.log('PASS Delayed deletion cannot clear a same-path draft in another workspace')
  } finally {
    await cdp.detach()
  }
}

async function checkReusedPath({ page, origin, first, markdown, request, button }) {
  const original = await markdown(first, 'Original.md', '# Original content')
  await page.goto(origin + '/knowledge/' + first.id)
  await chooseMode(page, '摘要列表')
  const more = button(page, '更多操作：Original.md')
  await more.waitFor()
  const details = files(first) + 'nodes/' + original.id
  const old = await request(page, details)
  await request(page, details, {
    method: 'PATCH', headers: { 'If-Match': `"v${old.treeVersion}"` },
    json: { parentId: old.parentId, name: 'Moved.md' },
  })
  await markdown(first, 'Original.md', '# Replacement')
  await more.click()
  const pending = page.waitForEvent('download')
  await menuItem(page, '下载').click()
  const download = await pending
  assert.equal(download.suggestedFilename(), 'Original.md')
  let content = ''
  for await (const chunk of await download.createReadStream()) content += chunk.toString()
  assert.equal(content, '# Original content')
  await download.delete()
  console.log('PASS Download from an outdated summary still uses the original node after path reuse')
}

async function checkTaskDrafts({ page, button, origin, request, run }) {
  const { projectId } = await request(page, '/v1/projects', {
    method: 'POST', json: { name: '步道手册 ' + run, clientRequestId: randomUUID() }, expected: 201,
  })
  await request(page, '/v1/projects/' + projectId + '/requirements', {
    method: 'POST', json: { title: '秋季步道资料', clientRequestId: randomUUID() }, expected: 201,
  })
  await page.goto(origin + '/tasks/' + projectId + '/requirements')
  await page.locator('.req-row').filter({ hasText: '秋季步道资料' }).waitFor()
  for (const action of ['添加子任务', '新建需求']) {
    await button(page, action).click()
    const form = page.getByRole('dialog').filter({ visible: true })
    const input = form.locator('input[data-field=title]')
    const text = '校对地形图 ' + action
    await input.fill(text)
    const original = await input.elementHandle()
    await page.route('**/v1/projects/tree', route => route.fulfill({ status: 503 }), { times: 1 })
    await page.evaluate(() => window.dispatchEvent(new Event('focus')))
    const alert = page.locator('.workspace-alert').filter({ hasText: '保留本次编辑' })
    await alert.waitFor()
    assert(await original.evaluate(el => el.isConnected), action + ' lost its draft after a transient error')
    await page.evaluate(() => window.dispatchEvent(new Event('focus')))
    await alert.waitFor({ state: 'hidden' })
    assert.equal(await input.inputValue(), text)
    await button(form, '取消').click()
    await form.waitFor({ state: 'hidden' })
  }
  await button(page, '添加子任务').click()
  const form = page.getByRole('dialog').filter({ visible: true })
  await form.locator('input[data-field=title]').fill('权限变化')
  await page.route('**/v1/projects/tree', route => route.fulfill({ status: 403 }), { times: 1 })
  await page.evaluate(() => window.dispatchEvent(new Event('focus')))
  await page.locator('.workspace-alert').filter({ hasText: '无法读取项目' }).waitFor()
  await form.waitFor({ state: 'hidden' })
  assert.equal(await page.locator('.req-row').count(), 0)
  console.log('PASS Requirement and child-task drafts survive a 503 and unmount after a 403')
}

async function checkAnnotations({ page, origin, second, markdown, button, eventually }) {
  const source = Array.from({ length: 80 }, (_, i) =>
    `## 第 ${i + 1} 段\n\n第 ${i + 1} 段的标记。远处的山被晨雾笼罩，溪水流过茂密的树林。`).join('\n\n')
  const note = await markdown(second, 'River.md', source)
  await page.goto(origin + '/knowledge/' + second.id + '/file/' + note.id + '?panel=preview')
  const frame = page.frameLocator('iframe[title="文档预览"]')
  const heading = frame.getByRole('heading', { name: '第 43 段', exact: true })
  await frame.locator('#kb-annotation-a11y').waitFor({ state: 'attached' })
  await heading.evaluate(async el => { await el.ownerDocument.fonts.ready })
  await heading.evaluate(el => el.scrollIntoView())
  await twoFrames(page)
  const paragraph = heading.locator('xpath=following-sibling::p[1]')
  const quote = '第 43 段的标记'
  await paragraph.evaluate((el, length) => {
    const doc = el.ownerDocument
    const range = doc.createRange()
    range.setStart(el.firstChild, 0)
    range.setEnd(el.firstChild, length)
    const selection = doc.getSelection()
    selection.removeAllRanges()
    selection.addRange(range)
    el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }))
  }, quote.length)
  await button(page, '评论').click()
  const comment = '下次走到这里，留意溪流的方向。'
  await page.getByLabel('写下评论').fill(comment)
  await button(page, '添加评论').click()
  await page.locator('.selection-comment-bubble').waitFor({ state: 'hidden' })
  const mark = () => page.locator('iframe[title="文档预览"]').evaluate(el => {
    const highlights = el.contentWindow.CSS.highlights.get('kb-annotation-active')
    const range = highlights && [...highlights][0]
    if (!range) return null
    const box = range.getBoundingClientRect()
    const frame = el.getBoundingClientRect()
    return { text: range.toString(), x: frame.left + box.left + 6, y: frame.top + box.top + 6 }
  })
  const before = await eventually(mark, 'annotation in the preview highlight registry')
  assert.equal(before.text, quote)
  assert.equal(await page.evaluate(() => CSS.highlights.has('kb-annotation-active')), false)
  await chooseMode(page, '文件树')
  await twoFrames(page)
  const after = await mark()
  assert.equal(after.text, quote)
  assert(Math.abs(after.y - before.y) < 3)
  assert(after.y > 0 && after.y < page.viewportSize().height)
  await page.mouse.move(after.x, after.y)
  await page.locator('.thread-hover-preview').getByText(comment).waitFor()
  await page.mouse.click(after.x, after.y)
  await page.locator('.discussion-thread').getByText(comment).waitFor()
  await chooseMode(page, '摘要列表')
  assert.equal((await mark()).text, quote)
  await button(page, '关闭讨论').click()
  // Hold an unrelated document's discussion read while returning to the annotated one.
  let paused
  await page.route('**/files/nodes/*/discussions?*', route => { paused = route }, { times: 1 })
  await button(summary(page), 'Trip.md').click()
  const held = await eventually(() => paused, 'delayed discussion read')
  const cancelled = page.waitForEvent('requestfailed', request => request === held.request())
  await button(summary(page), 'River.md').click()
  await cancelled
  await held.fulfill({ status: 503 })
  await heading.waitFor()
  assert.equal((await eventually(mark, 'annotation after a superseded read')).text, quote)
  console.log('PASS Mid-document annotation, hover and discussion stay on the same text when switching views')
  return note
}

const preference = 'cairn.knowledge.browseMode.v1'
const summary = page => page.locator('.summary-row')
const filter = page => page.getByRole('textbox', { name: '按文件名筛选' })

async function checkEditing({ page, origin, second, markdown, button, eventually }) {
  const sibling = await markdown(second, 'Rest.md', '# 休息点')
  await page.evaluate(key => localStorage.setItem(key, 'invalid'), preference)
  await page.goto(origin + '/knowledge/' + second.id + '/file/' + sibling.id + '?panel=preview&layout=b')
  const tree = page.locator('.el-tree')
  await tree.getByText('Rest.md', { exact: true }).waitFor()
  const divider = page.getByRole('separator', { name: '调整文件面板宽度' })
  const initialWidth = Number(await divider.getAttribute('aria-valuenow'))
  await divider.press('ArrowRight')
  await tree.locator('.el-tree-node__expand-icon:not(.is-leaf)').first().click()
  const child = tree.getByText('Notes.md', { exact: true })
  await child.waitFor()

  await button(page, '编辑').click()
  const editor = page.locator('.cm-content')
  await editor.click()
  assert.equal(await editor.getAttribute('aria-label'), '文档源码')
  await page.keyboard.press('Control+End')
  await page.keyboard.insertText(' 临时草稿')
  for (let i = 0; i < 4; i++) await page.keyboard.press('Shift+ArrowLeft')
  assert.equal(await page.evaluate(() => getSelection().toString()), '临时草稿')
  const original = await editor.elementHandle()
  const before = page.url()
  const length = await page.evaluate(() => history.length)
  const requests = []
  const record = r => { if (r.url().includes('/v1/')) requests.push(r.method() + ' ' + new URL(r.url()).pathname) }
  page.on('request', record)
  const switcher = browseTrigger(page).first()
  await switcher.press('Enter')
  assert.equal(await page.getByRole('menuitemradio', { name: '文件树' }).getAttribute('aria-checked'), 'true')
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('Enter')
  await filter(page).fill('River')
  await button(page, '定位当前文件').waitFor()
  assert.equal(await summary(page).count(), 1)
  await chooseMode(page, '文件树')
  await child.waitFor()
  assert.equal(Number(await divider.getAttribute('aria-valuenow')), initialWidth + 16)
  assert.equal(await tree.locator('.is-current .tree-name').first().textContent(), 'Rest.md')
  await chooseMode(page, '摘要列表')
  assert.equal(await filter(page).inputValue(), 'River')
  await button(page, '定位当前文件').click()
  await summary(page).locator('[aria-current=page]').waitFor()
  assert.equal(await filter(page).inputValue(), '')
  await twoFrames(page)
  page.off('request', record)
  assert.deepEqual(requests, [])
  assert.equal(page.url(), before)
  assert.equal(await page.evaluate(() => history.length), length)
  await button(summary(page), 'River.md').click()
  await button(page, '取消').last().click()
  await button(page, '取消').last().waitFor({ state: 'hidden' })
  await chooseMode(page, '文件树')
  assert(await original.evaluate(el => el.isConnected))
  await editor.focus()
  await page.waitForFunction(() => getSelection().toString() === '临时草稿')
  await page.keyboard.press('Control+z')
  assert.equal(await editor.innerText(), '# 休息点')
  await page.keyboard.insertText(' 保存演练')

  let writes = 0
  const save = async route => {
    if (route.request().method() === 'PUT' && ++writes === 1) {
      return route.fulfill({ status: 500, json: { title: '故障演练' } })
    }
    return route.continue()
  }
  await page.route('**/files/**', save)
  await page.keyboard.press('Control+s')
  await page.getByText('保存失败（500）', { exact: true }).waitFor()
  assert.equal(writes, 1)
  await page.locator('.unsaved-label').waitFor()
  assert.match(await editor.innerText(), /保存演练/)
  await page.keyboard.press('Control+s')
  await page.locator('.unsaved-label').waitFor({ state: 'hidden' })
  await page.unroute('**/files/**', save)
  assert.equal(writes, 2)
  await page.getByRole('tab', { name: '预览', exact: true }).click()
  await page.frameLocator('iframe[title="文档预览"]').getByText('休息点 保存演练').waitFor()
  console.log('PASS Tree width, local filter, draft, selection and undo survive layout changes. Failed save retries once')

  await button(page, '版本历史').click()
  const drawer = page.locator('.history-drawer')
  await page.waitForFunction(() => location.search.includes('compare='))
  const deepLink = page.url()
  await page.reload()
  await drawer.waitFor()
  const revisions = () => drawer.locator('select').evaluateAll(list => list.map(select => select.value))
  await eventually(async () => (await revisions()).filter(Boolean).length >= 2, 'history choices')
  const pair = await revisions()
  await drawer.getByRole('textbox', { name: /^基准 · v/ }).waitFor()
  await drawer.getByRole('textbox', { name: /^目标 · v/ }).waitFor()
  await chooseMode(drawer, '摘要列表')
  await twoFrames(page)
  assert.equal(page.url(), deepLink)
  assert.deepEqual(await revisions(), pair)
  const restoreRequests = []
  const trackRestore = req => {
    if (req.method() === 'POST' && req.url().includes('/revisions/') && req.url().endsWith('/restore')) restoreRequests.push(req.url())
  }
  page.on('request', trackRestore)
  const restoreBtn = button(drawer, '恢复此版').last()
  await restoreBtn.locator('xpath=../..').hover()
  await restoreBtn.click()
  const confirmRegion = drawer.getByRole('region', { name: '确认恢复版本' })
  await confirmRegion.waitFor()
  await button(confirmRegion, '取消').click()
  await confirmRegion.waitFor({ state: 'hidden' })
  page.off('request', trackRestore)
  assert.deepEqual(restoreRequests, [])
  const older = button(drawer, '查看此历史版本').last()
  await older.locator('xpath=../..').hover()
  await older.click()
  await button(page, '查看源码').click()
  assert.equal(await editor.getAttribute('contenteditable'), 'false')
  await chooseMode(page, '文件树')
  await page.locator('.history-snapshot-banner').waitFor()
  assert.equal(await editor.getAttribute('contenteditable'), 'false')
  assert.equal(await editor.innerText(), '# 休息点')
  console.log('PASS History deep link keeps both revisions and the earlier snapshot remains read-only')
}

async function checkManifest({ page, origin, first, second, markdown, button }) {
  const hill = await markdown(second, 'Hill.md', '# Hill')
  const hillNotes = await markdown(second, 'Hill.md/Notes.md', '# Hill notes')
  await page.goto(origin + '/knowledge/' + second.id)
  await page.locator('.el-tree').getByText('Hill.md', { exact: true }).waitFor()
  const reads = []
  const track = r => {
    if (r.url().includes('/v1/workspaces/')) reads.push(new URL(r.url()).pathname)
  }
  page.on('request', track)
  await chooseMode(page, '摘要列表')
  await filter(page).fill('no-such-name')
  await page.getByText('没有匹配的文件', { exact: false }).waitFor()
  await filter(page).press('Escape')
  await button(summary(page), 'Hill.md').waitFor()
  assert.deepEqual(reads, [])

  const endpoint = '/v1/workspaces/' + second.id + '/sync/manifest'
  await page.route(origin + endpoint, route => route.fulfill({ status: 413 }), { times: 1 })
  await button(page, '全部文件').click()
  const message = page.locator('.summary-rows [role=alert]')
  await message.filter({ hasText: '此空间较大' }).waitFor()
  await page.route(origin + endpoint, route => route.fulfill({ status: 503 }), { times: 1 })
  await button(message, '重试').click()
  await message.filter({ hasText: '503' }).waitFor()
  await button(message, '重试').click()
  await filter(page).fill('Notes')
  const paths = summary(page).locator('small')
  await paths.last().waitFor()
  assert.deepEqual((await paths.allTextContents()).sort(), ['Hill.md/Notes.md', 'Trip.md/Notes.md'])
  page.off('request', track)
  assert.deepEqual(reads, [endpoint, endpoint, endpoint])
  for (const [path, body] of [['Hill.md/Notes.md', 'Hill notes'], ['Trip.md/Notes.md', 'Second notes Fresh input']]) {
    await summary(page).locator(`[title="${path}"]`).press('Enter')
    await page.frameLocator('iframe[title="文档预览"]').getByText(body, { exact: true }).waitFor()
  }
  await page.goto(origin + '/knowledge/' + second.id + '/file/' + hillNotes.id)
  await button(page, '打开父文档').click()
  await page.frameLocator('iframe[title="文档预览"]').getByText('Hill', { exact: true }).waitFor()
  assert(page.url().includes('/file/' + hill.id))
  await page.reload()
  await filter(page).waitFor()
  await workspaceTrigger(page).click()
  await menuItem(page, first.name).click()
  await button(summary(page), 'Moved.md').waitFor()
  assert.equal(await summary(page).filter({ hasText: 'Hill.md' }).count(), 0)
  console.log('PASS Manifest is opt-in, retries a 413 and 503, distinguishes same-name files, opens parent from cold deep link, and clears on workspace change')
}

async function checkLayout(browser, { page, origin, second, longNote, button, eventually }, errors) {
  const path = origin + '/knowledge/' + second.id + '/file/' + longNote.id + '?panel=preview'
  await page.goto(path)
  const frame = page.locator('iframe[title="文档预览"]')
  const original = await frame.elementHandle()
  await page.locator('.summary-column').waitFor()
  const content = page.frameLocator('iframe[title="文档预览"]')
  const anchor = content.getByRole('heading', { name: '第 43 段', exact: true })
  await content.locator('#kb-annotation-a11y').waitFor({ state: 'attached' })
  await anchor.evaluate(el => el.scrollIntoView())
  await twoFrames(page)
  const initial = (await anchor.boundingBox()).y
  // In summary mode widths around 1378px put the preview on either side of its 868px breakpoint.
  for (const width of [1379, 1378, 1360, 1024, 1023, 761, 760, 390, 320, 1440]) {
    await page.setViewportSize({ width, height: 760 })
    await twoFrames(page)
    await eventually(async () => Math.abs((await anchor.boundingBox()).y - initial) < 10,
      'same visible paragraph at ' + width + 'px')
    const [line, available] = await anchor.evaluate(el => [el.getBoundingClientRect().width, el.ownerDocument.documentElement.clientWidth])
    assert(line <= 796 && (available < 844 || line >= 795), 'standard reading width at ' + width + 'px: ' + line)
  }
  // Verify B-mode scroll persistence and wide->inline active item reveal when enough rows exist.
  await page.setViewportSize({ width: 1440, height: 420 })
  await twoFrames(page)
  const scrollable = await page.locator('.summary-rows').evaluate(el => el.scrollHeight > el.clientHeight + 20)
  if (scrollable) {
    await page.locator('.summary-rows').evaluate(el => { el.scrollTop = el.scrollHeight - el.clientHeight })
    const saved = await page.locator('.summary-rows').evaluate(el => el.scrollTop)
    await chooseMode(page, '文件树')
    await twoFrames(page)
    await chooseMode(page, '摘要列表')
    await twoFrames(page)
    assert(await page.locator('.summary-rows').evaluate(el => el.scrollTop) >= Math.max(1, saved - 4), 'summary scroll should restore after switching views')
  }
  await page.setViewportSize({ width: 900, height: 760 })
  await twoFrames(page)
  const currentVisible = await page.locator('.summary-rows').evaluate(container => {
    const active = container.querySelector('.summary-row.current')
    if (!active) return true
    const c = container.getBoundingClientRect()
    const a = active.getBoundingClientRect()
    return a.bottom > c.top && a.top < c.bottom
  })
  assert(currentVisible, 'active summary row should stay visible after wide->inline collapse')
  await page.setViewportSize({ width: 1440, height: 760 })
  await twoFrames(page)
  await button(page, '更多工具').click()
  await button(page, '并排编辑').click()
  await page.locator('.cm-content').waitFor()
  for (const width of [1440, 1024, 1023, 761, 760, 390, 320, 1440]) {
    await page.setViewportSize({ width, height: 760 })
    await twoFrames(page)
    const actual = await page.evaluate(key => [
      document.documentElement.dataset.layout, document.documentElement.scrollWidth, localStorage.getItem(key),
    ], preference)
    assert.deepEqual(actual, [width <= 760 ? 'compact' : width < 1024 ? 'medium' : 'wide', width, 'summary'])
    if (width === 320) {
      const overflowing = await page.evaluate(() => {
        const bad = []
        for (const el of document.querySelectorAll('main, main *')) {
          if (!(el instanceof HTMLElement)) continue
          const style = getComputedStyle(el)
          if (style.display === 'none' || style.visibility === 'hidden') continue
          if (['auto', 'scroll', 'hidden', 'clip'].includes(style.overflowX)) continue
          if (el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 1) {
            bad.push(`${el.tagName}.${el.className}: ${el.scrollWidth}>${el.clientWidth}`)
          }
        }
        return bad.slice(0, 5)
      })
      assert.deepEqual(overflowing, [], 'inner containers must not overflow at 320px')
    }
    assert(await original.evaluate(el => el.isConnected))
  }
  await button(page, '收起文件面板').click()
  await button(page, '展开文件面板').click()
  await page.getByRole('tab', { name: '预览', exact: true }).click()
  await page.locator('.summary-column').waitFor()
  assert(await original.evaluate(el => el.isConnected))

  const phone = await browser.newPage({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, locale: 'zh-CN' })
  phone.setDefaultTimeout(12_000)
  phone.on('pageerror', error => errors.push(error.message))
  try {
    await phone.addInitScript(key => {
      for (const operation of ['getItem', 'setItem']) {
        const method = Storage.prototype[operation]
        Storage.prototype[operation] = function (...args) {
          if (args[0] === key) throw new DOMException('Storage unavailable', 'SecurityError')
          return method.apply(this, args)
        }
      }
    }, preference)
    await phone.goto(path)
    await button(phone, '返回文件树').waitFor()
    const last = phone.frameLocator('iframe[title="文档预览"]').locator('p').last()
    await last.evaluate(el => el.scrollIntoView({ block: 'end' }))
    await twoFrames(phone)
    const bounds = await last.boundingBox()
    const preview = await phone.locator('iframe[title="文档预览"]').boundingBox()
    assert(bounds.y > preview.y && bounds.y + bounds.height <= preview.y + preview.height + 1)
    await button(phone, '更多文档操作').tap()
    await chooseMode(phone, '摘要列表')
    await phone.getByText('本次已切换，无法记住浏览方式', { exact: false }).waitFor({ state: 'visible' })
    await button(phone, '返回摘要列表').tap()
    await phone.getByText('本次已切换，无法记住浏览方式', { exact: false }).waitFor({ state: 'visible' })
    await button(summary(phone), 'River.md').tap()
    await button(phone, '编辑').tap()
    await phone.locator('.cm-content').focus()
    await phone.keyboard.press('Control+End')
    await phone.keyboard.insertText(' 记录末行')
    const caretLine = phone.locator('.cm-line').filter({ hasText: '记录末行' })
    await caretLine.waitFor()
    await twoFrames(phone)
    assert((await caretLine.boundingBox()).y > 450, 'before keyboard, the caret should be below the reduced viewport')
    // Simulate a software keyboard reducing the visual viewport while the layout viewport stays put.
    await phone.evaluate(() => {
      Object.defineProperty(visualViewport, 'height', { value: 450, configurable: true })
      visualViewport.dispatchEvent(new Event('resize'))
    })
    await phone.locator('html.keyboard-open').waitFor({ state: 'attached' })
    const fits = async locator => {
      const rect = await locator.boundingBox()
      return rect && rect.y >= 0 && rect.y + rect.height <= 451
    }
    await eventually(() => fits(caretLine), 'last line above the keyboard')
    for (const name of ['保存', '返回阅读']) assert(await fits(button(phone, name)))
    await phone.evaluate(() => {
      delete visualViewport.height
      visualViewport.dispatchEvent(new Event('resize'))
    })
    await phone.setViewportSize({ width: 844, height: 390 })
    await twoFrames(phone)
    assert.equal(await phone.locator('html').getAttribute('data-layout'), 'compact')
    await button(phone, '返回摘要列表').tap()
    await button(phone, '取消').last().tap()
    await caretLine.waitFor()
    console.log('PASS Stable split preview at seven widths, touch navigation, unavailable preference storage and reduced visual viewport')
  } finally {
    await phone.context().close()
  }
}
