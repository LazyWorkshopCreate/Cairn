// @vitest-environment happy-dom
import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import DesktopPairing from './DesktopPairing.vue'
import {
  cancelExternalLogin,
  fetchServerAuthProviders,
  startExternalLogin,
} from './session'

vi.mock('./session', () => ({
  bootstrapLocalServer: vi.fn(),
  cancelExternalLogin: vi.fn().mockResolvedValue(undefined),
  cancelPairing: vi.fn(),
  confirmPairing: vi.fn(),
  fetchServerAuthProviders: vi.fn(),
  pendingPairing: vi.fn(),
  preparePairing: vi.fn(),
  startExternalLogin: vi.fn(),
}))

const mockFetch = vi.mocked(fetchServerAuthProviders)
const mockStart = vi.mocked(startExternalLogin)
const mockCancel = vi.mocked(cancelExternalLogin)

let app: App | undefined

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  vi.resetAllMocks()
})

it('fetches providers, warns on private HTTP for Google/GitHub, and supports waiting and cancel', async () => {
  let rejectStart!: (err: Error) => void
  mockFetch.mockResolvedValue({
    instanceId: 'inst-1',
    server: 'http://192.168.1.10:18760/',
    canonicalOrigin: 'http://192.168.1.10:18760',
    deviceBrowserLoginEnabled: true,
    privateHttp: true,
    providers: [
      { slug: 'google', kind: 'google', displayName: 'Google', loginUrl: '/v1/auth/oidc/providers/google/login' },
      { slug: 'github', kind: 'github', displayName: 'GitHub', loginUrl: '/v1/auth/oidc/providers/github/login' },
    ],
  })
  mockStart.mockImplementation(() => new Promise((_, reject) => { rejectStart = reject }))

  const root = document.createElement('div')
  document.body.append(root)
  app = createApp({
    render: () => h(DesktopPairing, { pending: null, connected: false }),
  })
  app.mount(root)

  const serverInput = root.querySelector<HTMLInputElement>('.provider-probe-form input[type=url]')!
  serverInput.value = 'http://192.168.1.10:18760'
  serverInput.dispatchEvent(new Event('input'))

  const privateChk = root.querySelector<HTMLInputElement>('.private-http-check input[type=checkbox]')!
  privateChk.checked = true
  privateChk.dispatchEvent(new Event('change'))

  root.querySelector<HTMLFormElement>('.provider-probe-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await vi.waitFor(() => expect(root.querySelectorAll('.browser-provider-btn')).toHaveLength(2))
  expect(root.querySelector('.provider-hint')?.textContent).toContain('HTTPS 或 localhost')
  expect(root.textContent).toContain('连接本机服务端')
  expect(root.textContent).toContain('配对链接')

  // Click Google -> waiting state -> Cancel calls cancelExternalLogin
  root.querySelectorAll<HTMLButtonElement>('.browser-provider-btn')[0]!.click()
  await nextTick()
  expect(root.querySelector('.browser-login-waiting')?.textContent).toContain('批准授权')
  root.querySelector<HTMLButtonElement>('.browser-login-waiting button')!.click()
  await nextTick()
  expect(mockCancel).toHaveBeenCalledOnce()

  rejectStart(new Error('已取消浏览器登录。'))
  await vi.waitFor(() => expect(root.querySelector('.browser-login-waiting')).toBeNull())
})
