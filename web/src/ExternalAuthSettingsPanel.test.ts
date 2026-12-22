// @vitest-environment happy-dom
import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type ExternalAuthSettingsResponse } from './api'
import ExternalAuthSettingsPanel from './ExternalAuthSettingsPanel.vue'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('./dialog', () => ({ confirmAction: vi.fn().mockResolvedValue(true) }))

const request = vi.mocked(api)
let app: App | undefined

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  vi.resetAllMocks()
})

function makeSettings(overrides: Partial<ExternalAuthSettingsResponse> = {}): ExternalAuthSettingsResponse {
  return {
    hostManagedPolicy: false,
    allowLocalLoopbackWithoutLogin: false,
    loopbackRequirePairing: false,
    canonicalOrigin: 'https://cairn.example.test',
    publicOriginIsHttps: true,
    outboundProxyConfigured: false,
    proxyAllowCustomOidc: false,
    allowPrivateOidcHosts: false,
    disableDbExternalAuth: false,
    externalAuthConfigured: true,
    providers: [
      {
        id: 'prov-1',
        slug: 'google',
        kind: 'google',
        displayName: 'Google',
        enabled: true,
        hostManaged: false,
        authority: 'https://accounts.google.com',
        normalizedIssuer: 'https://accounts.google.com',
        clientId: 'g-cid',
        hasSecret: false,
        secretNeedsReentry: true,
        scopes: 'openid email profile',
        allowedOwnerEmail: 'owner@gmail.com',
        googleSelectAccount: true,
        gitHubSelectAccount: false,
        displayOrder: 10,
        version: 1,
        readyToEnable: true,
        isBound: false,
        callbackUri: 'https://cairn.example.test/v1/auth/oidc/providers/google/callback',
      },
    ],
    bindings: [],
    ...overrides,
  }
}

it('shows secretNeedsReentry banner and completes pending bind ticket automatically', async () => {
  const onBindHandled = vi.fn()
  request.mockImplementation(async (path, opts) => {
    if (path === '/v1/auth/external-settings') return makeSettings()
    if (path === '/v1/auth/external-settings/bind/complete' && opts?.method === 'POST') return { binding: {} }
    return {}
  })
  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({
    render: () => h(ExternalAuthSettingsPanel, { bindStatus: 'pending', onBindHandled }),
  })
  app.mount(root)
  await vi.waitFor(() => expect(root.querySelector('.auth-reentry-banner')?.textContent).toContain('需要重新录入'))
  expect(request).toHaveBeenCalledWith('/v1/auth/external-settings/bind/complete', expect.objectContaining({ method: 'POST' }))
  expect(onBindHandled).toHaveBeenCalledOnce()
})

it('preserves a single draft across 3 dialog tabs and jumps to first invalid tab on validation failure', async () => {
  request.mockResolvedValue(makeSettings({ providers: [] }))
  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({ render: () => h(ExternalAuthSettingsPanel) })
  app.mount(root)
  await vi.waitFor(() => expect(root.textContent).toContain('添加自定义 OIDC'))

  const addBtn = [...root.querySelectorAll('button')].find(b => b.textContent?.trim() === '添加自定义 OIDC')!
  addBtn.click()
  await nextTick()

  const tabs = [...root.querySelectorAll<HTMLButtonElement>('.auth-dialog-tabs [role=tab]')]
  expect(tabs.map(t => t.textContent?.trim())).toEqual(['基础与凭据', '授权与绑定规则', '连通性与诊断'])

  // Fill displayName only on tab 1, leave slug/authority/clientId empty
  const nameInput = root.querySelector<HTMLInputElement>('#ext-display-name')!
  nameInput.value = 'Authentik'
  nameInput.dispatchEvent(new Event('input'))

  // Switch to tab 2, enable provider, submit -> should jump back to tab 1 (credentials) with errors
  tabs[1]!.click()
  await nextTick()
  expect(root.querySelector('#ext-display-name')).toBeNull()
  expect(root.querySelector('.auth-dialog-footer button[type=submit]')).not.toBeNull()
  const enabledChk = root.querySelector<HTMLInputElement>('#ext-enabled')!
  enabledChk.checked = true
  enabledChk.dispatchEvent(new Event('change'))

  // Switch to tab 3 and submit (Save & Cancel visible on every tab!)
  tabs[2]!.click()
  await nextTick()
  expect(root.querySelector('.auth-dialog-footer button[type=submit]')?.textContent?.trim()).toBe('保存')
  root.querySelector<HTMLFormElement>('.auth-dialog-body')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await nextTick()

  // Jumped back to Tab 1 with preserved displayName draft and validation alert
  expect(root.querySelector<HTMLInputElement>('#ext-display-name')?.value).toBe('Authentik')
  expect(root.querySelector('[role=alert]')?.textContent).toContain('Slug')
  await nextTick()
  expect(document.activeElement?.id).toBe('ext-slug')
})

it('disables bind on secretNeedsReentry, emits logout on current session unbind, shows canonical link, and supports deleteBinding=true', async () => {
  const { ApiError } = await import('./api')
  const { confirmAction } = await import('./dialog')
  vi.mocked(confirmAction).mockResolvedValue(true)
  const onLogout = vi.fn()
  const baseBinding = {
    id: 'bind-1',
    providerId: 'prov-2',
    originKind: 'database',
    providerKind: 'oidc',
    issuer: 'https://idp.example.test',
    subject: 'owner-sub',
    externalEmail: 'owner@example.test',
    boundAt: '2026-12-22T00:00:00Z',
  }
  const settings = makeSettings({
    providers: [
      makeSettings().providers[0]!, // secretNeedsReentry = true
      {
        id: 'prov-2',
        slug: 'my-idp',
        kind: 'oidc',
        displayName: 'My IdP',
        enabled: true,
        hostManaged: false,
        authority: 'https://idp.example.test',
        normalizedIssuer: 'https://idp.example.test',
        clientId: 'cid-2',
        hasSecret: false,
        secretNeedsReentry: false,
        scopes: 'openid profile email',
        googleSelectAccount: false,
        gitHubSelectAccount: false,
        displayOrder: 0,
        version: 1,
        readyToEnable: true,
        isBound: true,
        callbackUri: 'https://cairn.example.test/v1/auth/oidc/providers/my-idp/callback',
        binding: baseBinding,
      },
      {
        id: 'prov-3',
        slug: 'unbound-idp',
        kind: 'oidc',
        displayName: 'Unbound IdP',
        enabled: false,
        hostManaged: false,
        authority: 'https://other.example.test',
        normalizedIssuer: 'https://other.example.test',
        clientId: 'cid-3',
        hasSecret: true,
        secretNeedsReentry: false,
        scopes: 'openid profile email',
        googleSelectAccount: false,
        gitHubSelectAccount: false,
        displayOrder: 50,
        version: 1,
        readyToEnable: false,
        isBound: false,
        callbackUri: 'https://cairn.example.test/v1/auth/oidc/providers/unbound-idp/callback',
      },
    ],
    bindings: [baseBinding],
  })

  request.mockImplementation(async (path, opts) => {
    if (path === '/v1/auth/external-settings') return settings
    if (path === '/v1/auth/external-settings/providers/prov-3/bind/start') {
      throw new ApiError(409, '请前往规范域名', 'canonical_origin_required', undefined, undefined, 'https://canonical.example.test')
    }
    if (path === '/v1/auth/external-settings/providers/prov-2?version=1&deleteBinding=true' && opts?.method === 'DELETE') return {}
    if (path === '/v1/auth/external-settings/bindings/bind-1?revokeSessions=true' && opts?.method === 'DELETE') return {}
    if (path === '/v1/auth/external-settings/providers/prov-2' && opts?.method === 'PUT') return settings.providers[1]
    return {}
  })

  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({
    render: () => h(ExternalAuthSettingsPanel, { currentSessionIdentityId: 'bind-1', onLogout }),
  })
  app.mount(root)
  await vi.waitFor(() => expect(root.textContent).toContain('My IdP'))

  // Bind button for secretNeedsReentry provider is disabled
  const rows = [...root.querySelectorAll('.auth-provider-row')]
  const googleBindBtn = [...rows[0]!.querySelectorAll('button')].find(b => b.textContent?.trim() === '绑定账号')!
  expect(googleBindBtn.disabled).toBe(true)

  // canonical_origin_required renders actionable link
  const unboundBindBtn = [...rows[2]!.querySelectorAll('button')].find(b => b.textContent?.trim() === '绑定账号')!
  unboundBindBtn.click()
  await vi.waitFor(() => {
    const link = root.querySelector<HTMLAnchorElement>('.auth-canonical-link')
    expect(link?.getAttribute('href')).toBe('https://canonical.example.test/settings?tab=auth')
  })

  // Edit public PKCE-only OIDC (hasSecret=false): change clientId & keep displayOrder=0
  const editBtn = [...rows[1]!.querySelectorAll('button')].find(b => b.textContent?.trim() === '编辑')!
  editBtn.click()
  await nextTick()
  const cidInput = root.querySelector<HTMLInputElement>('#ext-client-id')!
  cidInput.value = 'cid-2-new'
  cidInput.dispatchEvent(new Event('input'))
  root.querySelector<HTMLFormElement>('.auth-dialog-body')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await vi.waitFor(() => expect(request).toHaveBeenCalledWith(
    '/v1/auth/external-settings/providers/prov-2',
    expect.objectContaining({
      method: 'PUT',
      body: expect.stringContaining('"displayOrder":0'),
    }),
  ))

  // Wait for onSaved -> load() to finish and remount the provider list
  await vi.waitFor(() => expect(root.querySelector('.auth-dialog')).toBeNull())
  await vi.waitFor(() => expect(root.querySelectorAll('.auth-provider-row').length).toBe(3))

  // Delete provider with deleteBinding=true checkbox
  const rowsAfterEdit = [...root.querySelectorAll('.auth-provider-row')]
  const delBtn = [...rowsAfterEdit[1]!.querySelectorAll('button')].find(b => b.textContent?.trim() === '删除')!
  delBtn.click()
  await vi.waitFor(() => expect(root.querySelector('[aria-label="确认删除登录提供商"] input[type=checkbox]')).not.toBeNull())
  const delChk = root.querySelector<HTMLInputElement>('[aria-label="确认删除登录提供商"] input[type=checkbox]')!
  delChk.checked = true
  delChk.dispatchEvent(new Event('change'))
  ;[...root.querySelectorAll<HTMLButtonElement>('[aria-label="确认删除登录提供商"] button')].find(b => b.textContent?.trim() === '确认删除')!.click()
  await vi.waitFor(() => expect(request).toHaveBeenCalledWith(
    '/v1/auth/external-settings/providers/prov-2?version=1&deleteBinding=true',
    expect.objectContaining({ method: 'DELETE' }),
  ))

  // Wait for load() after delete to remount the list
  await vi.waitFor(() => expect(root.querySelector('[aria-label="确认删除登录提供商"]')).toBeNull())
  await vi.waitFor(() => expect(root.querySelectorAll('.auth-provider-row').length).toBe(3))

  // Unbind current session with revokeSessions=true emits logout
  const rowsAfterDelete = [...root.querySelectorAll('.auth-provider-row')]
  const unbindBtn = [...rowsAfterDelete[1]!.querySelectorAll('button')].find(b => b.textContent?.trim() === '解绑…')!
  unbindBtn.click()
  await vi.waitFor(() => expect(root.querySelector('[aria-label="确认解绑外部身份"] input[type=checkbox]')).not.toBeNull())
  const revChk = root.querySelector<HTMLInputElement>('[aria-label="确认解绑外部身份"] input[type=checkbox]')!
  revChk.checked = true
  revChk.dispatchEvent(new Event('change'))
  ;[...root.querySelectorAll<HTMLButtonElement>('[aria-label="确认解绑外部身份"] button')].find(b => b.textContent?.trim() === '确认解绑')!.click()
  await vi.waitFor(() => expect(onLogout).toHaveBeenCalledOnce())
})

it('shows emergency banner and disables mutations when disableDbExternalAuth is true', async () => {
  request.mockResolvedValue(makeSettings({ disableDbExternalAuth: true }))
  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({ render: () => h(ExternalAuthSettingsPanel) })
  app.mount(root)
  await vi.waitFor(() => expect(root.textContent).toContain('CAIRN_DISABLE_DB_EXTERNAL_AUTH=true'))
  const addBtn = [...root.querySelectorAll<HTMLButtonElement>('button')].find(b => b.textContent?.trim() === '添加自定义 OIDC')!
  const toggleBtn = root.querySelector<HTMLButtonElement>('[role=switch]')!
  expect(addBtn.disabled).toBe(true)
  expect(toggleBtn.disabled).toBe(true)
})

it('triggers strong confirmation when enabling first provider in loopback session with stored recovery false', async () => {
  const { confirmAction } = await import('./dialog')
  vi.mocked(confirmAction).mockResolvedValue(false)
  request.mockResolvedValue(makeSettings({ allowLocalLoopbackWithoutLogin: false, providers: [] }))
  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({ render: () => h(ExternalAuthSettingsPanel, { isLoopbackSession: true }) })
  app.mount(root)
  await vi.waitFor(() => expect(root.textContent).toContain('添加 Google 登录'))
  ;[...root.querySelectorAll<HTMLButtonElement>('button')].find(b => b.textContent?.trim() === '添加 Google 登录')!.click()
  await nextTick()
  const cid = root.querySelector<HTMLInputElement>('#ext-client-id')!
  cid.value = 'google-cid'
  cid.dispatchEvent(new Event('input'))
  const sec = root.querySelector<HTMLInputElement>('#ext-client-secret')!
  sec.value = 'google-sec'
  sec.dispatchEvent(new Event('input'))
  const tabs = [...root.querySelectorAll<HTMLButtonElement>('.auth-dialog-tabs [role=tab]')]
  tabs[1]!.click()
  await nextTick()
  const email = root.querySelector<HTMLInputElement>('#ext-allowed-email')!
  email.value = 'owner@gmail.com'
  email.dispatchEvent(new Event('input'))
  const enabled = root.querySelector<HTMLInputElement>('#ext-enabled')!
  enabled.checked = true
  enabled.dispatchEvent(new Event('change'))
  root.querySelector<HTMLFormElement>('.auth-dialog-body')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await vi.waitFor(() => expect(confirmAction).toHaveBeenCalledOnce())
})
