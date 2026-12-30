import { randomBytes } from 'node:crypto'
import { fillSetup } from './verify_vault_setup.mjs'
import assert from 'node:assert/strict'

const [binary, mode, evidence] = process.argv.slice(2)
const mobile = mode === 'mobile'
const origin = 'http://127.0.0.1:' + Number(process.env.CAIRN_PORT)
const settings = origin + '/settings?tab=vault'
const secret = () => randomBytes(24).toString('hex')
const phrase = secret()
let step = 'launch'
let browser
try {
  const { chromium } = await import(process.env.PLAYWRIGHT_MODULE || 'playwright')
  browser = await chromium.launch()
  console.log(mode, 'Chromium', browser.version())
  const options = { isMobile: mobile, hasTouch: mobile,
    viewport: mobile ? { width: 390, height: 844 } : { width: 1440, height: 960 } }
  const context = await browser.newContext(options)
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin })
  const page = await context.newPage()
  page.setDefaultTimeout(6000)
  const vault = page.locator('.vault')
  const button = (name, root = vault) => root.getByRole('button', { name, exact: true })
  async function click(name, root) {
    step = name
    const target = button(name, root)
    if (mobile) await target.tap()
    else await target.click()
  }

  step = 'settings'
  await page.goto(settings)
  step = 'deep link and responsive tab'
  const tab = page.getByRole('tab', { name: '机密库', selected: true })
  await button('申请操作编号').waitFor()
  async function visibleTab({ width }) {
    step = 'selected tab at ' + width
    // Cairn updates its layout on the next frame. A hit test against the
    // previous layout can pass before the resize event has been handled.
    await page.waitForFunction(w => innerWidth === w &&
      document.documentElement.dataset.layout === (w === 390 ? 'compact' : 'wide'), width)
    await tab.waitFor()
    await page.waitForFunction(() => {
      const selected = document.querySelector('[role=tab][aria-selected=true]')
      if (!selected || document.documentElement.scrollWidth > innerWidth) return false
      const r = selected.getBoundingClientRect()
      return r.left >= 0 && r.right <= innerWidth && r.top >= 0 && r.bottom <= innerHeight &&
        [r.left + 2, r.right - 2].every(x => selected.contains(document.elementFromPoint(x, r.top + r.height / 2)))
    })
  }
  await visibleTab(options.viewport)
  await button('申请操作编号').focus()
  for (const viewport of [{ width: 390, height: 844 }, { width: 1440, height: 960 }, options.viewport]) {
    await page.setViewportSize(viewport)
    await visibleTab(viewport)
    assert(await button('申请操作编号').evaluate(el => el === document.activeElement))
  }
  console.log(mode, 'PASS selected tab, page width and focus')
  await click('申请操作编号')
  step = 'host setup'
  await fillSetup(binary, vault, phrase)
  await click('启用机密库')
  await button('新建条目').waitFor()
  console.log(mode, 'PASS cold start and interactive setup')

  const entry = title => vault.locator('button.vault-entry').filter({ hasText: title })
  const mask = '••••••••'
  const value = vault.locator('.vault-value').first()
  async function snapshot(name) {
    step = 'masked layout ' + name
    await page.evaluate(() => document.fonts.ready)
    assert(await vault.evaluate(root => {
      const controls = [...root.querySelectorAll('button, input, select, textarea')].filter(c => c.offsetWidth)
      return root.scrollWidth <= root.clientWidth + 1 && controls.every((c, i) => {
        const r = c.getBoundingClientRect()
        return r.left >= -1 && r.right <= innerWidth + 1 && c.scrollWidth <= c.clientWidth + 1 &&
          controls.slice(i + 1).every(other => {
            const b = other.getBoundingClientRect()
            return r.right <= b.left || b.right <= r.left || r.bottom <= b.top || b.bottom <= r.top
          })
      })
    }))
    assert((await vault.locator('.vault-value').allTextContents()).every(v => v === mask))
    assert.equal(await vault.locator('input[type=password], textarea, code').count(), 0)
    await page.screenshot({ animations: 'disabled', path: evidence + '/' + mode + '-' + name + '.png' })
  }

  const titles = { password: '实验室登录', token: '开发令牌', text: '安全备忘' }
  const original = secret()
  for (const [kind, title] of Object.entries(titles)) {
    await click('新建条目')
    const input = vault.getByLabel('标题')
    if (kind === 'password') {
      await click('组织')
      await click('保存')
      await vault.getByRole('alert').waitFor()
      assert(await input.evaluate(e => e === document.activeElement))
    }
    await input.fill(title)
    await vault.getByLabel('类型').selectOption(kind)
    const first = kind === 'password' ? original : secret()
    await vault.locator('#vault-' + kind).fill(first)
    await click('组织')
    const folder = vault.getByLabel('目录', { exact: true })
    if (kind === 'password') {
      await folder.fill('长'.repeat(121))
      await click('内容')
      await click('保存')
      await vault.getByRole('alert').filter({ hasText: '目录最多 120 个字符' }).waitFor()
      assert(await folder.evaluate(el => el === document.activeElement))
    }
    await folder.fill(kind === 'token' ? '  研发  ' : '测试')
    await vault.getByLabel('标签').fill('本地,演示')
    await click('保存')
    await entry(title).waitFor()
    if (kind === 'token') {
      // Exercise the first saved version before any edit can normalize its folder.
      assert((await entry(title).locator('small').textContent()).includes(' · 研发 · '))
      for (const query of ['  研发  ', '研发']) {
        await entry(titles.password).waitFor()
        assert.equal(await vault.getByLabel('查找条目').inputValue(), '')
        assert.equal(await vault.getByLabel('标签', { exact: true }).inputValue(), '')
        await folder.fill(query)
        await click('查找')
        await vault.getByText('条目 · 1', { exact: true }).waitFor()
        assert.deepEqual(await vault.locator('button.vault-entry strong').allTextContents(), [title])
        await click('清空')
        await vault.getByText('条目 · 2', { exact: true }).waitFor()
      }
      console.log(mode, 'PASS folder-only lookup with and without surrounding spaces')
    }
    await vault.getByLabel('查找条目').fill(title)
    await click('查找')
    await vault.getByText('条目 · 1', { exact: true }).waitFor()
    await entry(title).click()
    await click('显示')
    await button('隐藏').waitFor()
    assert(await value.innerText() === first)
    await click('隐藏')
    await click('编辑')
    await click('替换')
    const replacement = secret()
    await vault.locator('#vault-' + kind).fill(replacement)
    await click('保存')
    await entry(title).filter({ hasText: '第 2 版' }).click()
    await click('复制')
    await vault.getByRole('status').filter({ hasText: '已复制' }).waitFor()
    assert(await page.evaluate(async expected => await navigator.clipboard.readText() === expected, replacement))
    assert.equal(await value.innerText(), mask)
    await click('返回列表')
  }
  console.log(mode, 'PASS create, search, reveal, edit and clipboard for all types')
  await snapshot('list')
  await entry(titles.password).click()
  await click('版本记录')
  await click('前滚为新版本')
  await vault.getByLabel('当前库口令').fill(phrase)
  await click('确认前滚为新版本')
  await entry(titles.password).filter({ hasText: '第 3 版' }).click()
  await button('显示').waitFor()
  await snapshot('detail')
  await click('显示')
  await button('隐藏').waitFor()
  assert(await value.innerText() === original)
  const start = Date.now()
  await button('显示').waitFor({ timeout: 21500 })
  assert(Date.now() - start >= 18500 && await value.innerText() === mask)
  await click('移入回收站')
  await click('确认移入回收站')
  await vault.getByText('已移入回收站。').waitFor()
  await click('回收站')
  await entry(titles.password).click()
  await click('恢复条目')
  await vault.getByText('回收站为空。').waitFor()
  await click('全部条目')
  await entry(titles.password).waitFor()
  console.log(mode, 'PASS version promotion, 20s masking and restore')

  const unlock = async (root, password) => {
    await root.getByLabel('库口令', { exact: true }).fill(password)
    await click('解锁', root)
  }
  step = 'create Markdown fixture'
  const { workspace, id } = await page.evaluate(async () => {
    const { defaultWorkspaceId: workspace } = await (await fetch('/v1/workspaces')).json()
    const { csrfToken } = await (await fetch('/v1/auth/csrf')).json()
    const response = await fetch('/v1/workspaces/' + workspace + '/files/Manual.md', {
      method: 'PUT', headers: { 'Content-Type': 'text/markdown', 'If-None-Match': '*', 'X-CSRF-TOKEN': csrfToken },
      body: '# Public manual'
    })
    if (response.status !== 201) throw Error()
    return { workspace, id: (await response.json()).id }
  })
  const openSidebar = async () => {
    await click(mobile ? '更多文档操作' : '更多工具', page)
    await click('关联机密', page)
    await page.getByRole('dialog', { name: '关联机密' }).waitFor()
  }
  await page.goto(origin + '/knowledge/' + workspace + '/file/' + id + '?panel=preview')
  await openSidebar()
  await click('解锁')
  await unlock(vault, phrase)
  await click('添加关联')
  const linked = page.waitForResponse(r => r.request().method() === 'PUT' && r.url().includes('/links/'))
  await entry(titles.password).click()
  const itemId = (await linked).url().split('/').at(-1)
  await button('打开').waitFor()
  await snapshot('note')
  await click('关闭')
  await openSidebar()
  await click('打开')
  await click('显示')
  await button('隐藏').waitFor()
  assert(await value.innerText() === original)
  await click('锁定此标签页')
  await button('解锁').waitFor()
  assert(!(await vault.innerText()).includes(titles.password))
  await click('关闭')

  step = 'guest share'
  const url = await page.evaluate(async path => {
    const { csrfToken } = await (await fetch('/v1/auth/csrf')).json()
    const response = await fetch(path, {
      method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken },
      body: JSON.stringify({ includeSubpages: false })
    })
    if (response.status !== 201) throw Error()
    return (await response.json()).url
  }, '/v1/workspaces/' + workspace + '/files/nodes/' + id + '/shares')
  const share = new URL(url, origin)
  assert(share.origin === origin && share.pathname.startsWith('/share/'))
  const guest = await browser.newPage(options)
  const responses = []
  guest.on('response', response => {
    if (response.request().resourceType() === 'fetch') responses.push(response.text())
  })
  await guest.goto(share.href)
  await guest.frameLocator('iframe').getByRole('heading', { name: 'Public manual' }).waitFor({ timeout: 8000 })
  assert(!(await guest.locator('iframe').getAttribute('sandbox')).includes('allow-scripts'))
  const visible = [await guest.content(), ...await Promise.all(responses)].join('\n')
  for (const marker of [itemId, original, titles.password, '关联机密']) assert(!visible.includes(marker))
  await guest.close()
  console.log(mode, 'PASS private note link, reopen, lock and independent visitor')

  await page.bringToFront()
  await openSidebar()
  await click('解锁')
  await unlock(vault, phrase)
  await click('解除')
  await click('确认解除')
  await vault.getByText('此笔记尚未关联机密。').waitFor()
  await click('关闭')
  await click('设置', page)
  step = 'shared unlock in settings'
  await page.getByRole('tab', { name: '机密库' }).click()
  await entry(titles.password).waitFor()

  step = 'second tab initially locked'
  const second = await context.newPage()
  second.setDefaultTimeout(6000)
  const other = second.locator('.vault')
  await second.goto(settings)
  await button('解锁', other).waitFor()
  assert.equal(await other.locator('.vault-entry').count(), 0)
  await unlock(other, phrase)
  await button('新建条目', other).waitFor()
  await click('锁定此标签页', other)
  await button('解锁', other).waitFor()
  await page.bringToFront()
  await entry(titles.password).click()
  await click('显示')
  await button('隐藏').waitFor()
  assert(await value.innerText() === original)
  step = 'leave and return'
  await page.goto(origin + '/knowledge')
  await page.waitForURL(/\/knowledge\/[a-f0-9-]{36}$/)
  assert.equal(await value.count(), 0)
  assert(!(await page.locator('body').innerText()).includes(original))
  await page.goBack()
  await page.getByRole('tab', { name: '机密库' }).click()
  await button('解锁').waitFor()
  assert.equal(await value.count(), 0)
  await unlock(vault, phrase)
  await entry(titles.password).click()
  await click('显示')
  await button('隐藏').waitFor()
  await page.reload()
  await page.getByRole('tab', { name: '机密库' }).click()
  await button('解锁').waitFor()
  assert.equal(await value.count(), 0)
  console.log(mode, 'PASS same-tab settings, separate tab lock and reload')

  await second.bringToFront()
  await unlock(other, phrase)
  await button('新建条目', other).waitFor()
  await page.bringToFront()
  await unlock(vault, phrase)
  await click('更换库口令')
  const next = secret()
  await vault.getByLabel('当前库口令').fill(phrase)
  await vault.getByLabel('新库口令').fill(next)
  await vault.getByLabel('重复新口令').fill(next)
  await click('确认更换库口令')
  await vault.getByRole('status').filter({ hasText: '口令已更换' }).waitFor()
  await second.bringToFront()
  if (await button('查找', other).isVisible()) await click('查找', other)
  await button('解锁', other).waitFor()
  assert.equal(await other.locator('.vault-entry').count(), 0)
  await second.close()
  await unlock(vault, phrase)
  await vault.getByRole('alert').filter({ hasText: '口令或启用码无效' }).waitFor()
  await unlock(vault, next)
  await entry(titles.password).click()
  await click('显示')
  await button('隐藏').waitFor()
  assert(await value.innerText() === original)
  await click('隐藏')
  console.log(mode, 'PASS passphrase rotation, revoked tab and preserved contents')

  // Wait on actual server/browser deadlines. Keep the idle tab untouched while
  // the original tab exercises re-confirmation and permanent removal.
  step = 'start idle tab'
  const idle = await context.newPage()
  const inactive = idle.locator('.vault')
  idle.setDefaultTimeout(8000)
  await idle.goto(settings)
  await unlock(inactive, next)
  await inactive.locator('.vault-entry').first().waitFor()
  const idleStart = Date.now()
  await page.bringToFront()
  step = 'two-minute confirmation window'
  await new Promise(resolve => setTimeout(resolve, 121000))
  await click('显示')
  await button('重验口令').waitFor()
  assert.equal(await value.textContent(), mask)
  await vault.getByLabel('库口令', { exact: true }).fill(next)
  await click('重验口令')
  await vault.getByRole('status').filter({ hasText: '已确认' }).waitFor()
  assert.equal(await value.textContent(), mask)
  await click('显示')
  await button('隐藏').waitFor()
  assert(await value.innerText() === original)
  await click('隐藏')
  await click('移入回收站')
  await click('确认移入回收站')
  await vault.getByText('已移入回收站。').waitFor()
  await click('回收站')
  await entry(titles.password).click()
  await click('永久清除')
  await vault.getByLabel('当前库口令').fill(next)
  await click('确认永久清除')
  await vault.getByText('回收站为空。').waitFor()
  console.log('PASS confirmation expiry, explicit repeat and purge')
  step = 'five-minute idle lock'
  await button('解锁', inactive).waitFor({ timeout: 310000 - (Date.now() - idleStart) })
  assert(Date.now() - idleStart >= 295000)
  assert.equal(await inactive.locator('.vault-entry').count(), 0)
  await inactive.getByRole('alert').filter({ hasText: '授权已过期' }).waitFor()
  console.log('PASS idle lock')
} catch (error) {
  console.error(mode, 'FAIL', step, error.name, error.stack?.match(/verify_vault_browser\.mjs:\d+:\d+/g))
  process.exitCode = 1
} finally {
  await browser?.close()
}
