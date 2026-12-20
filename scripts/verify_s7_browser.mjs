import assert from 'node:assert/strict'

const [address, phase] = process.argv.slice(2)
assert(process.env.CAIRN_S7_BROWSER_HARNESS === '1' && address && ['oidc', 'recovery', 'fallback'].includes(phase),
  'Run this script through S7PersonalOidcTests with CAIRN_S7_BROWSER_PUBLISH set.')
const target = URL.parse(address)
assert(target && ['http:', 'https:'].includes(target.protocol)
  && ['127.0.0.1', 'localhost', '[::1]'].includes(target.hostname) && target.href === target.origin + '/',
  'The browser harness requires an HTTP or HTTPS loopback origin.')
const { origin } = target
const { chromium } = await import(process.env.PLAYWRIGHT_MODULE || 'playwright')
const browser = await chromium.launch()
let step = 'opening Cairn'
try {
  const context = await browser.newContext()
  const page = await context.newPage()
  const login = page.getByRole('link', { name: '使用 OIDC 登录' })
  const recovery = page.getByRole('button', { name: '使用本机恢复登录' })
  const path = value => new URL(value, origin).pathname
  const workspaces = response => path(response.url()) === '/v1/workspaces' && response.status() === 200
  const bootstrap = request => path(request.url()) === '/v1/auth/bootstrap'
  const signIn = async () => {
    await login.click()
    const [response] = await Promise.all([
      page.waitForResponse(workspaces),
      page.getByRole('link', { name: 'Authorize owner', exact: true }).click(),
    ])
    assert((await response.json()).defaultWorkspaceId)
  }
  const logout = async () => {
    const [response] = await Promise.all([
      page.waitForResponse(reply => path(reply.url()) === '/v1/auth/logout'),
      page.getByRole('button', { name: '退出', exact: true }).click(),
    ])
    assert.equal(response.status(), 204)
    await login.waitFor()
    assert(!(await context.cookies()).some(cookie =>
      ['cairn_session', 'cairn_refresh', 'cairn_csrf', 'cairn_oidc_tx'].includes(cookie.name)))
  }

  let bootstrapRequests = 0
  page.on('request', request => { if (bootstrap(request)) bootstrapRequests++ })
  await page.goto(phase === 'fallback' ? origin + '/?oidc_error=access_denied&oidcError=provider_error&view=detail#selection' : origin)
  await login.waitFor()
  if (phase === 'oidc') {
    step = 'signing in with the approved account'
    assert.equal(await recovery.count(), 0)
    await signIn()
    step = 'signing out'
    await logout()
    step = 'signing in again after logout'
    await signIn()
    await logout()

    step = 'rejecting the second account'
    await login.click()
    const [denied] = await Promise.all([
      page.waitForResponse(reply => path(reply.url()) === '/v1/auth/oidc/callback'),
      page.getByRole('link', { name: 'Authorize second account', exact: true }).click(),
    ])
    assert.equal(denied.status(), 403)
    assert.equal(denied.headers()['cache-control'], 'no-store')
    await page.getByRole('heading', { name: /OIDC 登录被拒绝/ }).waitFor()
    assert(!(await context.cookies()).some(cookie => ['cairn_session', 'cairn_oidc_tx'].includes(cookie.name)))
    await page.getByRole('link', { name: '返回 Cairn' }).click()
    await page.getByRole('alert').filter({ hasText: 'OIDC 登录被拒绝' }).waitFor()
  } else if (phase === 'fallback') {
    step = 'checking the fallback login options before recovery'
    await page.locator('#pair').waitFor()
    await recovery.waitFor()
    await page.getByRole('alert').filter({ hasText: 'OIDC 登录被拒绝' }).waitFor()
    const loginUrl = new URL(await login.getAttribute('href'))
    assert.equal(loginUrl.origin, 'http://localhost:' + target.port)
    assert.equal(loginUrl.pathname, '/v1/auth/oidc/login')
    assert.equal(loginUrl.searchParams.get('returnTo'), '/?view=detail#selection')
    assert.equal(bootstrapRequests, 0)
    assert(!(await context.cookies()).some(cookie => cookie.name === 'cairn_session'))
    console.log('S7 Chromium fallback ready before recovery')
    // The database assertion runs in the test process while the browser waits for EOF.
    for await (const _ of process.stdin) { /* Wait for the database check. */ }
    step = 'clicking fallback recovery'
    const [response] = await Promise.all([
      page.waitForResponse(reply => bootstrap(reply.request())),
      recovery.click(),
    ])
    assert.equal(response.status(), 200)
    await page.getByRole('status').filter({ hasText: '此浏览器已连接。' }).waitFor()
    assert.equal(bootstrapRequests, 1)
    assert((await context.cookies()).some(cookie => cookie.name === 'cairn_session'))
  } else {
    step = 'using loopback recovery'
    await recovery.waitFor()
    await Promise.all([page.waitForResponse(workspaces), recovery.click()])
    await logout()
    await page.reload()
    await recovery.waitFor()
    assert(!(await context.cookies()).some(cookie => cookie.name === 'cairn_session'))
    step = 'opening the knowledge share'
    const visitor = await context.newPage()
    const share = await visitor.goto(new URL(process.env.CAIRN_S7_SHARE_PATH, origin).href)
    assert.equal(share.status(), 200)
    step = 'opening the published site'
    const site = await visitor.goto(new URL(process.env.CAIRN_S7_SITE_PATH, origin).href)
    assert.equal(site.status(), 200)
    await visitor.getByText('S7 published page').waitFor()
  }
  console.log(`S7 Chromium ${phase} passed`)
} catch (error) {
  // Playwright can include credential-bearing navigation URLs in its error text.
  const reason = error.message?.match(/net::ERR_[A-Z_]+/)?.[0] ?? error.name
  console.error(`S7 Chromium ${phase} failed while ${step} (${reason}).`)
  process.exitCode = 1
} finally {
  await browser.close()
}
