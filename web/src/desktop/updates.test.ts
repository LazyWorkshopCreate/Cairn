import { createApp, h, nextTick, type App as VueApp } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({
  invoke: vi.fn(),
  api: vi.fn(),
  openExternal: vi.fn(),
  sessionStatus: vi.fn(),
  isDesktop: true,
}))

vi.mock('@tauri-apps/api/core', () => ({
  invoke: mocks.invoke,
}))

vi.mock('../platform', () => ({
  isDesktopShell: () => mocks.isDesktop,
}))

vi.mock('../api', () => ({
  api: mocks.api,
}))

vi.mock('./bridge', () => ({
  openExternal: mocks.openExternal,
}))

vi.mock('./session', () => ({
  sessionStatus: mocks.sessionStatus,
}))

import DesktopUpdateBanner from './DesktopUpdateBanner.vue'
import DesktopVersionPanel from './DesktopVersionPanel.vue'
import {
  UPDATE_CHECK_INTERVAL_MS,
  checkForDesktopUpdates,
  compareSemVer,
  desktopUpdateState,
  dismissDesktopUpdate,
  evaluateDesktopUpdate,
  parseSemVer,
  resetDesktopUpdateState,
  startDesktopUpdateMonitor,
  resolveSafeDownloadUrl,
  type PublicDownloadItem,
} from './updates'

async function flushUi(rounds = 6) {
  for (let i = 0; i < rounds; i += 1) {
    await Promise.resolve()
    await nextTick()
  }
}

function makeItem(overrides: Partial<PublicDownloadItem> = {}): PublicDownloadItem {
  return {
    id: 'desktop-windows-x64',
    label: 'Windows 10/11 · x64',
    fileName: 'cairn-desktop-windows-x64.exe',
    available: true,
    sizeBytes: 1024,
    version: '0.3.0',
    minSupportedVersion: '0.1.0',
    notes: '支持新版体验与安全修复',
    downloadPath: '/downloads/desktop-windows-x64',
    ...overrides,
  }
}

describe('Desktop client update check and UI reminders', () => {
  let activeApp: VueApp<Element> | null = null
  let host: HTMLElement | null = null
  const memoryStore = new Map<string, string>()
  const storageStub = {
    getItem: (key: string) => memoryStore.get(key) ?? null,
    setItem: (key: string, value: string) => { memoryStore.set(key, String(value)) },
    removeItem: (key: string) => { memoryStore.delete(key) },
    clear: () => { memoryStore.clear() },
    key: (index: number) => Array.from(memoryStore.keys())[index] ?? null,
    get length() { return memoryStore.size },
  }

  beforeEach(() => {
    mocks.isDesktop = true
    mocks.invoke.mockReset()
    mocks.api.mockReset()
    mocks.openExternal.mockReset()
    mocks.sessionStatus.mockReset()
    memoryStore.clear()
    Object.defineProperty(window, 'localStorage', { value: storageStub, configurable: true })
    resetDesktopUpdateState()

    mocks.invoke.mockResolvedValue({ version: '0.2.0', platform: 'windows-x64' })
    mocks.sessionStatus.mockResolvedValue({
      signedIn: true, instanceId: 'first', accessEpoch: 1,
      userId: 'u-1',
      displayName: '测试用户',
      server: 'https://work.example.test/',
      lastVerifiedAt: null,
    })
  })

  afterEach(() => {
    activeApp?.unmount()
    activeApp = null
    host?.remove()
    host = null
    memoryStore.clear()
    resetDesktopUpdateState()
  })

  function mountComponent(renderFn: () => ReturnType<typeof h>) {
    host = document.createElement('div')
    document.body.appendChild(host)
    activeApp = createApp({ render: renderFn })
    activeApp.mount(host)
  }

  it('parses and compares strict SemVer versions accurately', () => {
    expect(parseSemVer('0.2.0')).toEqual([0, 2, 0])
    expect(parseSemVer('0.1.0-rc.1')).toEqual([0, 1, 0, 'rc', 1])
    expect(compareSemVer(parseSemVer('0.2.9')!, parseSemVer('0.10.0')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('1.0.0')!, parseSemVer('0.9.9')!)).toBe(1)
    expect(compareSemVer(parseSemVer('0.2.0')!, parseSemVer('0.2.0')!)).toBe(0)
    expect(compareSemVer(parseSemVer('0.1.0-alpha')!, parseSemVer('0.1.0-alpha.1')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('0.1.0-alpha.1')!, parseSemVer('0.1.0-beta')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('0.1.0-rc.1')!, parseSemVer('0.1.0-rc.2')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('0.1.0-rc.2')!, parseSemVer('0.1.0-rc.10')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('0.1.0-rc.10')!, parseSemVer('0.1.0')!)).toBe(-1)
    expect(compareSemVer(parseSemVer('0.1.0-1')!, parseSemVer('0.1.0-rc.1')!)).toBe(-1)

    for (const invalid of ['', '0.2', 'v0.2.0', '01.2.0', '0.2.0-', '0.2.0-rc..1', '0.2.0-01', '0.2.0+build', '0.2.0.1']) {
      expect(parseSemVer(invalid), `should reject ${invalid}`).toBeNull()
    }
  })

  it('enforces same-origin /downloads/ path validation and rejects unsafe URLs', () => {
    expect(
      resolveSafeDownloadUrl('https://work.example.test', '/downloads/desktop-windows-x64'),
    ).toBe('https://work.example.test/downloads/desktop-windows-x64')

    for (const unsafe of [
      'https://evil.example/downloads/desktop-windows-x64',
      '//evil.example/downloads/desktop-windows-x64',
      '/downloads/../v1/auth/me',
      '/downloads/desktop-windows-x64/../../secret',
      '/downloads/.hidden',
      '/downloads/',
      '/v1/public/downloads',
      '/downloads/desktop-windows-x64?next=https://evil.example',
      '/downloads/desktop-windows-x64#hash',
      '/downloads/a\\b',
    ]) {
      expect(
        resolveSafeDownloadUrl('https://work.example.test/', unsafe),
        `should reject ${unsafe}`,
      ).toBeNull()
    }

    const rejected = evaluateDesktopUpdate(
      { version: '0.2.0', platform: 'windows-x64' },
      'https://work.example.test/',
      [makeItem({ downloadPath: 'https://evil.example/fake.exe' })],
    )
    expect(rejected.status).toBe('unavailable')
    expect(rejected.downloadUrl).toBeNull()
  })

  it('evaluates required, available, up_to_date, and unavailable states', () => {
    const info = { version: '0.2.0', platform: 'windows-x64' }
    const server = 'https://work.example.test/'

    const published = evaluateDesktopUpdate(info, server, [makeItem({ version: '0.3.0', downloadPath: null })])
    expect(published.status).toBe('available')
    expect(published.downloadUrl).toBe('https://work.example.test/downloads/desktop-windows-x64')

    expect(
      evaluateDesktopUpdate(info, server, [makeItem({ version: '0.3.0', minSupportedVersion: '0.2.5' })]).status,
    ).toBe('required')
    expect(
      evaluateDesktopUpdate(info, server, [makeItem({ version: '0.3.0', minSupportedVersion: '0.2.0' })]).status,
    ).toBe('available')
    expect(
      evaluateDesktopUpdate(info, server, [makeItem({ version: '0.2.0', minSupportedVersion: '0.1.0' })]).status,
    ).toBe('up_to_date')
    expect(
      evaluateDesktopUpdate(info, server, [makeItem({ available: false })]).status,
    ).toBe('unavailable')
  })

  it('persists dismissal per server and version, never permanently dismisses required updates, and throttles 6h background checks', async () => {
    mocks.api.mockResolvedValue([makeItem({ version: '0.3.0', minSupportedVersion: '0.1.0' })])

    const t0 = 1_700_000_000_000
    await checkForDesktopUpdates({ force: false, now: t0 })
    expect(mocks.api).toHaveBeenCalledWith('/v1/public/downloads', { networkOnly: true })
    expect(desktopUpdateState.status).toBe('available')
    expect(desktopUpdateState.dismissed).toBe(false)

    // Within 6 hours, non-forced check skips network call
    await checkForDesktopUpdates({ force: false, now: t0 + UPDATE_CHECK_INTERVAL_MS - 1000 })
    expect(mocks.api).toHaveBeenCalledTimes(1)

    // Dismiss v0.3.0 for current server
    expect(dismissDesktopUpdate()).toBe(true)
    expect(desktopUpdateState.dismissed).toBe(true)

    // After restart, checking same server + same version remains dismissed
    resetDesktopUpdateState()
    await checkForDesktopUpdates({ force: false, now: t0 + UPDATE_CHECK_INTERVAL_MS + 1000 })
    expect(desktopUpdateState.status).toBe('available')
    expect(desktopUpdateState.dismissed).toBe(true)

    // Newer version v0.3.1 is NOT dismissed
    mocks.api.mockResolvedValue([makeItem({ version: '0.3.1', minSupportedVersion: '0.1.0' })])
    await checkForDesktopUpdates({ force: true, now: t0 + UPDATE_CHECK_INTERVAL_MS + 2000 })
    expect(desktopUpdateState.status).toBe('available')
    expect(desktopUpdateState.dismissed).toBe(false)

    // Required update cannot be dismissed
    mocks.api.mockResolvedValue([makeItem({ version: '0.4.0', minSupportedVersion: '0.3.0' })])
    await checkForDesktopUpdates({ force: true, now: t0 + UPDATE_CHECK_INTERVAL_MS + 3000 })
    expect(desktopUpdateState.status).toBe('required')
    expect(dismissDesktopUpdate()).toBe(false)
    expect(desktopUpdateState.dismissed).toBe(false)
  })

  it('invalidates the catalog inside the TTL on a new instance or pairing', async () => {
    mocks.api.mockResolvedValueOnce([makeItem()]).mockResolvedValueOnce([makeItem({ version: '0.4.0' })])
    await checkForDesktopUpdates()
    mocks.sessionStatus.mockResolvedValue({
      signedIn: true, server: 'https://work.example.test/', instanceId: 'second', accessEpoch: 2,
    })
    await checkForDesktopUpdates()
    expect(desktopUpdateState.latestVersion).toBe('0.4.0')
    expect(mocks.api).toHaveBeenCalledTimes(2)
  })

  it('ignores an old catalog response after the monitor stops and a different server is paired', async () => {
    let finish!: (items: PublicDownloadItem[]) => void
    mocks.api.mockReturnValueOnce(new Promise<PublicDownloadItem[]>(resolve => { finish = resolve }))
    const stop = startDesktopUpdateMonitor()
    await flushUi()
    expect(mocks.api).toHaveBeenCalledTimes(1)
    stop()
    mocks.sessionStatus.mockResolvedValue({
      signedIn: true, server: 'https://other.example.test/', instanceId: 'second', accessEpoch: 2,
    })
    mocks.api.mockResolvedValueOnce([makeItem({ version: '0.5.0' })])
    await checkForDesktopUpdates()
    finish([makeItem()])
    await flushUi()
    expect(desktopUpdateState.server).toBe('https://other.example.test/')
    expect(desktopUpdateState.latestVersion).toBe('0.5.0')
  })

  it('never renders update UI or calls IPC on Web browsers', async () => {
    mocks.isDesktop = false
    desktopUpdateState.status = 'available'
    desktopUpdateState.currentVersion = '0.2.0'
    desktopUpdateState.latestVersion = '0.3.0'
    desktopUpdateState.downloadUrl = 'https://work.example.test/downloads/desktop-windows-x64'

    await checkForDesktopUpdates({ force: true })
    expect(mocks.invoke).not.toHaveBeenCalled()
    expect(mocks.api).not.toHaveBeenCalled()

    mountComponent(() => h('div', [h(DesktopUpdateBanner), h(DesktopVersionPanel)]))
    await flushUi()

    expect(host?.querySelector('.desktop-update-banner')).toBeNull()
    expect(host?.querySelector('.desktop-version-card')).toBeNull()
  })

  it('renders desktop update banner with download and dismiss actions, hiding dismiss when required', async () => {
    mocks.api.mockResolvedValue([
      makeItem({ version: '0.3.0', minSupportedVersion: '0.1.0', notes: '离线体验升级' }),
    ])
    await checkForDesktopUpdates({ force: true })

    mountComponent(() => h(DesktopUpdateBanner))
    await flushUi()

    const banner = host?.querySelector('.desktop-update-banner')
    expect(banner).not.toBeNull()
    expect(banner?.textContent).toContain('发现新版客户端 v0.3.0（当前 v0.2.0）')
    expect(banner?.textContent).toContain('离线体验升级')

    mocks.invoke.mockResolvedValueOnce('/tmp/cairn-desktop-windows-x64.exe')
    host?.querySelector<HTMLButtonElement>('.desktop-update-download')?.click()
    await flushUi()
    expect(mocks.invoke).toHaveBeenLastCalledWith('download_desktop_update', {
      expectedSession: { server: 'https://work.example.test/', instanceId: 'first', accessEpoch: 1 },
      downloadPath: '/downloads/desktop-windows-x64',
      fileName: 'cairn-desktop-windows-x64.exe',
      expectedSha256: null,
    })

    host?.querySelector<HTMLButtonElement>('.desktop-update-dismiss')?.click()
    await flushUi()
    expect(host?.querySelector('.desktop-update-banner')).toBeNull()

    // Required update re-shows banner without dismiss button
    mocks.api.mockResolvedValue([
      makeItem({ version: '0.4.0', minSupportedVersion: '0.3.0', notes: '关键兼容更新' }),
    ])
    await checkForDesktopUpdates({ force: true })
    await flushUi()

    const requiredBanner = host?.querySelector('.desktop-update-banner.required')
    expect(requiredBanner).not.toBeNull()
    expect(requiredBanner?.textContent).toContain('请升级客户端至 v0.4.0（当前 v0.2.0）')
    expect(host?.querySelector('.desktop-update-dismiss')).toBeNull()
  })

  it('supports manual update check in DesktopVersionPanel across up-to-date, available, and network-error states', async () => {
    mountComponent(() => h(DesktopVersionPanel))
    await flushUi()

    expect(host?.textContent).toContain('客户端版本 v0.2.0')

    // 1. Up to date
    mocks.api.mockResolvedValueOnce([makeItem({ version: '0.2.0', minSupportedVersion: '0.1.0' })])
    const checkBtn = () => Array.from(host?.querySelectorAll<HTMLButtonElement>('button') ?? [])
      .find(btn => btn.textContent?.includes('检查更新'))!
    checkBtn().click()
    await flushUi()
    expect(host?.textContent).toContain('已是最新版')

    // 2. New version available + download click
    mocks.api.mockResolvedValueOnce([makeItem({ version: '0.3.0', notes: '功能优化' })])
    checkBtn().click()
    await flushUi()
    expect(host?.textContent).toContain('发现新版 v0.3.0')
    expect(host?.textContent).toContain('功能优化')
    const downloadBtn = Array.from(host?.querySelectorAll<HTMLButtonElement>('button') ?? [])
      .find(btn => btn.textContent?.includes('下载新版'))
    expect(downloadBtn).toBeTruthy()
    mocks.invoke.mockResolvedValueOnce('/tmp/cairn-desktop-windows-x64.exe')
    downloadBtn?.click()
    await flushUi()
    expect(mocks.invoke).toHaveBeenLastCalledWith('download_desktop_update', {
      expectedSession: { server: 'https://work.example.test/', instanceId: 'first', accessEpoch: 1 },
      downloadPath: '/downloads/desktop-windows-x64',
      fileName: 'cairn-desktop-windows-x64.exe',
      expectedSha256: null,
    })

    // 3. Network error
    mocks.api.mockRejectedValueOnce(new Error('network down'))
    checkBtn().click()
    await flushUi()
    expect(host?.textContent).toContain('暂无法联网检查')
  })
})
