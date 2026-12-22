// @vitest-environment happy-dom
import { createApp, h, nextTick, ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'

const invoke = vi.hoisted(() => vi.fn())
vi.mock('@tauri-apps/api/core', () => ({ invoke }))
vi.mock('@tauri-apps/api/event', () => ({ listen: vi.fn(async () => () => {}) }))
vi.mock('../platform', () => ({ isDesktopShell: () => true }))
vi.mock('vue-router', () => ({
  useRoute: () => ({ name: 'knowledge' }),
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() }),
  RouterLink: { props: ['to'], template: '<a :href="to"><slot /></a>' },
}))
vi.mock('../WorkbenchView.vue', () => ({ default: { render: () => h('main', '缓存知识库') } }))
vi.mock('../mobile/layout', () => ({ startLayoutTracking: vi.fn(), stopLayoutTracking: vi.fn() }))
vi.mock('../api', () => ({
  advanceWebAuthBoundary: vi.fn(),
  onSessionExpired: () => () => {},
  api: vi.fn(async () => ({ defaultWorkspaceId: 'ws1', workspaces: [{ id: 'ws1', ownerUserId: 'owner' }] })),
}))

import DesktopPairing from './DesktopPairing.vue'
import DesktopRecovery from './DesktopRecovery.vue'
import App from '../App.vue'
import type { DesktopAccessStatus, PairingPreview } from './session'

const mounted: (() => void)[] = []
afterEach(() => {
  mounted.splice(0).forEach(unmount => unmount())
  invoke.mockReset()
})

function mount(render: () => ReturnType<typeof h>) {
  const host = document.createElement('div')
  document.body.append(host)
  const app = createApp({ render })
  app.mount(host)
  mounted.push(() => { app.unmount(); host.remove() })
  return host
}

describe('desktop pairing and recovery', () => {
  it('lets the user review a pasted link and separately consent to private HTTP', async () => {
    const pending = ref<PairingPreview | null>(null)
    const preview = { id: 'request', server: 'http://192.168.0.4:18760/', privateHttp: true, fingerprint: null }
    invoke.mockResolvedValueOnce(preview)
    const host = mount(() => h(DesktopPairing, {
      pending: pending.value,
      connected: false,
      onPending: value => { pending.value = value },
    }))
    const input = host.querySelector<HTMLInputElement>('form.pairing-form input[type="password"]')!
    input.value = 'cairn://pair?s=http%3A%2F%2F192.168.0.4%3A18760&k=fixture'
    input.dispatchEvent(new Event('input'))
    host.querySelector('form.pairing-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
    await vi.waitFor(() => expect(host.textContent).toContain(preview.server))
    expect(input.value).toBe('')
    const confirm = host.querySelector<HTMLButtonElement>('button.primary-button')!
    expect(confirm.disabled).toBe(true)
    expect(invoke.mock.calls.map(call => call[0])).toEqual(['prepare_pairing'])

    const consent = host.querySelector<HTMLInputElement>('input[type=checkbox]')!
    consent.checked = true
    consent.dispatchEvent(new Event('change'))
    await nextTick()
    expect(confirm.disabled).toBe(false)
    invoke.mockResolvedValueOnce({ signedIn: true })
    const name = host.querySelector<HTMLInputElement>('input[maxlength="80"]')!
    expect(name.value).toBe('Cairn Desktop')
    name.value = 'Office Cairn'
    name.dispatchEvent(new Event('input'))
    confirm.click()
    expect(invoke).toHaveBeenLastCalledWith('confirm_pairing', { id: 'request', privateHttp: true, deviceName: 'Office Cairn' })
  })

  it.each([
    ['a'.repeat(80), 'a'.repeat(81)],
    ['a'.repeat(78) + '😀', 'a'.repeat(79) + '😀'],
  ])('keeps the pending request while correcting the UTF-16 device-name boundary', async (valid, invalid) => {
    const pending = ref<PairingPreview | null>({
      id: 'request', server: 'https://personal.example/', privateHttp: false, fingerprint: null,
    })
    const host = mount(() => h(DesktopPairing, {
      pending: pending.value,
      connected: false,
      onPending: value => { pending.value = value },
    }))
    const name = host.querySelector<HTMLInputElement>('input[maxlength="80"]')!
    const confirm = host.querySelector<HTMLButtonElement>('button.primary-button')!
    name.value = invalid
    name.dispatchEvent(new Event('input'))
    await nextTick()
    expect(confirm.disabled).toBe(true)
    confirm.click()
    expect(invoke).not.toHaveBeenCalled()
    expect(pending.value?.id).toBe('request')
    name.value = valid
    name.dispatchEvent(new Event('input'))
    await nextTick()
    expect(confirm.disabled).toBe(false)
    invoke.mockResolvedValueOnce({ signedIn: true })
    confirm.click()
    await vi.waitFor(() => expect(pending.value).toBeNull())
    expect(invoke).toHaveBeenCalledExactlyOnceWith('confirm_pairing', {
      id: 'request', privateHttp: false, deviceName: valid,
    })
  })

  it.each([
    ['network_offline', '任务、报表及站点管理需要联网'],
    ['lease_expired', '离线租约已到期'],
    ['device_revoked', '设备授权已撤销'],
  ] as [DesktopAccessStatus, string][])('presents %s and keeps draft export available', (status, message) => {
    const exportDrafts = vi.fn()
    const host = mount(() => h(DesktopRecovery, {
      status, message: '', busy: false, onExport: exportDrafts,
      summary: { summaryVersion: 1, pendingOps: 2, conflicts: 1, hasUnsynced: true, workspaces: [] },
    }))
    expect(host.textContent).toContain(message)
    expect(host.textContent).toContain('待同步 2 项')
    Array.from(host.querySelectorAll('button')).find(button => button.textContent === '导出草稿')!.click()
    expect(exportDrafts).toHaveBeenCalledOnce()
  })

  it('mounts cached knowledge from local session status without reconnecting at startup', async () => {
    invoke.mockImplementation(async (command: string) => {
      if (command === 'session_status') return { signedIn: true, server: 'http://localhost:18760/' }
      if (command === 'session_access_status') return 'network_offline'
      if (command === 'pending_pairing') return null
      if (command === 'unsynced_summary') return { hasUnsynced: false }
      throw new Error('unexpected startup IPC')
    })
    const host = mount(() => h(App))
    await vi.waitFor(() => expect(host.textContent).toContain('缓存知识库'), { timeout: 500 })
    expect(invoke.mock.calls.map(call => call[0])).not.toContain('reconnect_desktop')
  })
})
