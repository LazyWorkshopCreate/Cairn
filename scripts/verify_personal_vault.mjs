import assert from 'node:assert/strict'
import { randomBytes } from 'node:crypto'
import { readFileSync, writeFileSync } from 'node:fs'
import { fillSetup } from './verify_vault_setup.mjs'
import { spawnSync } from 'node:child_process'
import { setTimeout as delay } from 'node:timers/promises'

const [binary, phase, evidence, mode] = process.argv.slice(2)
const origin = 'http://127.0.0.1:' + Number(process.env.CAIRN_PORT)
const secret = () => randomBytes(24).toString('hex')
const phrase = secret()
let browser
let step = 'launch'
try {
  const { chromium } = await import(process.env.PLAYWRIGHT_MODULE || 'playwright')
  browser = await chromium.launch()
  const mobile = mode === 'mobile'
  const page = await browser.newPage({ isMobile: mobile, hasTouch: mobile,
    viewport: mobile ? { width: 390, height: 844 } : { width: 1440, height: 960 } })
  page.setDefaultTimeout(10000)
  const vault = page.locator('.vault')
  const button = name => vault.getByRole('button', { name, exact: true })
  const click = async name => {
    step = name
    if (mobile) await button(name).tap()
    else await button(name).click()
  }
  const host = (args, input, expected = 0) => {
    const result = spawnSync(binary, args, { input, timeout: 90000 })
    assert.equal(result.status, expected)
    return result.stdout
  }
  async function api(path, method = 'GET', body, expected = 200) {
    return page.evaluate(async ({ path, method, body, expected }) => {
      const headers = {}
      if (body) {
        const { csrfToken } = await (await fetch('/v1/auth/csrf')).json()
        headers['X-CSRF-TOKEN'] = csrfToken
        headers['Content-Type'] = 'application/json'
      }
      const response = await fetch(path, { method, headers, body: JSON.stringify(body) })
      if (response.status !== expected) throw Error()
      return response.json()
    }, { path, method, body, expected })
  }
  const settings = origin + '/settings?tab=vault'
  const input = readFileSync(0, 'utf8')
  const fixture = phase === 'restored' ? JSON.parse(input) : { token: secret() }
  async function visitorStatus(expected, path = fixture.path) {
    const guest = await browser.newPage()
    const url = new URL(path, origin)
    assert(url.origin === origin && url.pathname.startsWith('/share/'))
    assert.equal((await guest.goto(url.href)).status(), expected)
    await guest.close()
  }
  if (phase === 'restored') {
    step = 'isolated visitor and unpaired owner'
    await visitorStatus(404)
    await page.goto(settings)
    await page.getByLabel('粘贴浏览器配对链接').waitFor()
    assert.equal(await vault.count(), 0)
    host(['vault-open-public', '--reviewed'], undefined, 1)
    // Use the same confirmed POST as /pair-web without putting a key in a URL.
    step = 'host pairing'
    const { code } = JSON.parse(host(['pair', 'web']))
    await api('/v1/auth/pairing-codes/redeem-web', 'POST', { code })
  }
  await page.goto(settings)
  await click('申请操作编号')
  step = 'host setup'
  await fillSetup(binary, vault, phrase)
  const start = Date.now()
  await click('启用机密库')
  await button('新建条目').waitFor()
  const tokenEntry = vault.locator('button.vault-entry').filter({ hasText: '摘要测试令牌' })
  async function disabled() {
    await vault.getByText(/已停用（Disabled）/).waitFor()
    assert.equal(await vault.getByText(/库授权 · 有效/).count(), 0)
  }
  async function grant(capture) {
    await tokenEntry.click()
    await click('授权后台摘要')
    const scope = vault.getByLabel('授权范围')
    await scope.locator('option').filter({ hasText: fixture.workspace }).waitFor({ state: 'attached' })
    assert(await button('核对授权').isDisabled())
    await scope.selectOption({ index: 1 })
    const minutes = vault.getByLabel('分钟（')
    const uses = vault.getByLabel('次数（')
    for (const [field, invalid, valid] of [[minutes, '1441', '60'], [uses, '501', '7']]) {
      await field.fill(invalid)
      assert(await field.evaluate(el => el.validity.rangeOverflow))
      await field.fill(valid)
    }
    await click('核对授权')
    const confirmation = vault.getByLabel('重验库口令')
    await confirmation.waitFor()
    assert(await confirmation.evaluate(el => el === document.activeElement))
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth))
    const summary = await vault.innerText()
    for (const text of [fixture.workspace, '授权 60 分钟，最多 7 次', '第 1 版',
      'POST https://api.deepseek.com/chat/completions', '20,000 字符', '每次发送或重试均扣一次']) {
      assert(summary.includes(text))
    }
    if (capture) {
      assert.equal(await confirmation.inputValue(), '')
      assert(!summary.includes(fixture.token))
      await page.screenshot({ path: evidence + '/' + mode + '-scope.png', animations: 'disabled' })
    }
    await confirmation.fill(phrase)
    await click('确认授权并切换来源')
    await vault.getByText('库授权 · 有效 · 剩余 7 次').waitFor()
    await vault.getByText(/机密库（VaultManaged）/).waitFor()
    await vault.getByText('空间 · ' + fixture.workspace, { exact: true }).waitFor()
  }
  if (phase === 'source') {
    step = 'prepare workspace share'
    fixture.workspace = (await api('/v1/workspaces')).defaultWorkspaceId
    const share = await api('/v1/workspaces/' + fixture.workspace + '/shares', 'POST', {}, 201)
    fixture.path = new URL(share.url, origin).pathname
    fixture.share = share.id
    await visitorStatus(200)
    await click('新建条目')
    await vault.getByLabel('标题').fill('摘要测试令牌')
    await vault.getByLabel('类型').selectOption('token')
    await vault.locator('#vault-token').fill(fixture.token)
    await click('保存')
    await grant(true)
    await click('撤销并停用')
    await click('取消')
    await vault.getByText('库授权 · 有效 · 剩余 7 次').waitFor()
    await click('撤销并停用')
    await click('确认停用后台')
    await disabled()
    await click('返回令牌')
    await click('返回列表')
    await click('后台摘要')
    await disabled()
    console.log('PASS scoped grant, budget, stop and re-entry')
    await click('返回列表')
    await grant(false)
    step = 'encrypted backup while grant active'
    host(['backup', process.env.HOME + '/archive', '--passphrase-stdin'], input + '\n')
    await click('撤销并停用')
    await click('确认停用后台')
    await disabled()
    await api('/v1/shares/' + fixture.share + '/state', 'PUT', { state: 'disabled' })
    writeFileSync(Number(process.env.FIXTURE_FD), JSON.stringify(fixture))
    console.log('PASS encrypted backup and post-snapshot withdrawal')
  }
  if (phase === 'restored') {
    step = 'recovery warning'
    await tokenEntry.waitFor()
    // Inspect the actual first list paint before scrolling or clicking the page.
    const title = vault.getByText('恢复隔离中 · 暂勿开放公开入口', { exact: true })
    await title.waitFor()
    const unobscured = await title.evaluate(el => {
      const header = document.querySelector('.vault-top').getBoundingClientRect()
      const lines = Array.from(el.getClientRects())
      return el.parentElement === document.activeElement && lines.length > 0 && lines.every(r =>
        r.top >= header.bottom && r.bottom <= innerHeight && r.left >= 0 && r.right <= innerWidth &&
        [r.left + 2, r.right - 2].every(x => [r.top + 2, r.bottom - 2].every(y =>
          el.contains(document.elementFromPoint(x, y)))))
    })
    assert.equal(await vault.locator('input[type=password], .vault-value').count(), 0)
    assert(!(await vault.innerText()).includes(fixture.token))
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth))
    await page.screenshot({ path: evidence + '/' + mode + '-recovery.png', animations: 'disabled' })
    assert(unobscured)
    console.log(mode, 'PASS focused recovery notice above the fold')
    await tokenEntry.click()
    await click('显示')
    await button('隐藏').waitFor()
    assert(await vault.locator('.vault-value').innerText() === fixture.token)
    await click('隐藏')
    await click('授权后台摘要')
    await disabled()
    await vault.getByText('恢复隔离期间，请保持后台停用。').waitFor()
    assert.equal(await button('核对授权').count(), 0)
    step = 'withdraw old share and review'
    await visitorStatus(404)
    await api('/v1/shares/' + fixture.share + '/state', 'PUT', { state: 'disabled' })
    host(['vault-open-public', '--reviewed'])
    await page.goto(settings)
    await vault.getByLabel('库口令', { exact: true }).fill(phrase)
    await click('解锁')
    await tokenEntry.waitFor()
    assert.equal(await vault.getByText(/恢复隔离中/).count(), 0)
    await click('后台摘要')
    await disabled()
    await visitorStatus(404)
    const fresh = await api('/v1/workspaces/' + fixture.workspace + '/shares', 'POST', {}, 201)
    await visitorStatus(200, new URL(fresh.url, origin).pathname)
    await api('/v1/shares/' + fresh.id + '/state', 'PUT', { state: 'disabled' })
    await visitorStatus(404)
    console.log('PASS host pairing, restored token, isolated recovery and disabled grant after review')
  }
  if (phase === 'absolute') {
    for (const minute of [3, 6, 9, 12, 14]) {
      await delay(start + minute * 60000 - Date.now())
      const response = page.waitForResponse(r => r.url().endsWith('/vault/items/search'))
      await click('查找')
      assert.equal((await response).status(), 200)
      console.log('PASS metadata search at minute', minute)
    }
    step = 'absolute deadline'
    await button('解锁').waitFor({ timeout: 75000 })
    const elapsed = Date.now() - start
    assert(elapsed >= 899000 && elapsed < 910000)
    await vault.getByRole('alert').filter({ hasText: '授权已过期' }).waitFor()
    console.log('PASS absolute lock after', Math.round(elapsed / 1000), 'seconds')
  }
} catch (error) {
  console.error('FAIL', phase, step, error.name, error.stack?.match(/verify_personal_vault\.mjs:\d+:\d+/g))
  process.exitCode = 1
} finally {
  await browser?.close()
}
