import { invoke } from '@tauri-apps/api/core'
import { reactive } from 'vue'
import { api } from '../api'
import { isDesktopShell } from '../platform'
import { openExternal } from './bridge'
import { sessionStatus } from './session'

export interface DesktopAppInfo {
  version: string
  platform: string
}

export interface PublicDownloadItem {
  id: string
  label: string
  fileName: string
  available: boolean
  sizeBytes: number | null
  version?: string | null
  minSupportedVersion?: string | null
  commit?: string | null
  sha256?: string | null
  notes?: string | null
  publishedAt?: string | null
  downloadPath?: string | null
}

export type DesktopUpdateStatus =
  | 'idle'
  | 'checking'
  | 'up_to_date'
  | 'available'
  | 'required'
  | 'unavailable'
  | 'error'

export interface DesktopUpdateState {
  status: DesktopUpdateStatus
  currentVersion: string | null
  platform: string | null
  server: string | null
  latestVersion: string | null
  minSupportedVersion: string | null
  notes: string | null
  downloadUrl: string | null
  dismissed: boolean
  checkedAt: number | null
}

export interface DesktopUpdateEvaluation {
  status: 'up_to_date' | 'available' | 'required' | 'unavailable'
  latestVersion: string | null
  minSupportedVersion: string | null
  notes: string | null
  downloadUrl: string | null
}

export const UPDATE_CHECK_INTERVAL_MS = 6 * 60 * 60 * 1000
export type SemVer = [number, number, number, ...(number | string)[]]
const DISMISSED_STORAGE_KEY = 'cairn.desktop.update.dismissed.v1'
const SEMVER_PATTERN = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$/
const SAFE_ARTIFACT_ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]*$/

export const desktopUpdateState = reactive<DesktopUpdateState>({
  status: 'idle',
  currentVersion: null,
  platform: null,
  server: null,
  latestVersion: null,
  minSupportedVersion: null,
  notes: null,
  downloadUrl: null,
  dismissed: false,
  checkedAt: null,
})

let cachedAppInfo: DesktopAppInfo | null = null
let inFlightCheck: Promise<DesktopUpdateState> | null = null

export function parseSemVer(raw: string | null | undefined): SemVer | null {
  if (!raw) return null
  const trimmed = raw.trim()
  const match = SEMVER_PATTERN.exec(trimmed)
  if (!match) return null
  const result: SemVer = [Number(match[1]), Number(match[2]), Number(match[3])]
  if (match[4]) {
    for (const part of match[4].split('.')) {
      if (/^\d+$/.test(part)) {
        if (part.length > 1 && part.startsWith('0')) return null
        result.push(Number(part))
      } else {
        result.push(part)
      }
    }
  }
  return result
}

export function compareSemVer(a: SemVer, b: SemVer): -1 | 0 | 1 {
  for (let i = 0; i < 3; i += 1) {
    const left = a[i] as number
    const right = b[i] as number
    if (left < right) return -1
    if (left > right) return 1
  }
  const aHasPre = a.length > 3
  const bHasPre = b.length > 3
  if (!aHasPre && !bHasPre) return 0
  if (!aHasPre) return 1
  if (!bHasPre) return -1
  const shared = Math.min(a.length, b.length)
  for (let i = 3; i < shared; i += 1) {
    const left = a[i]!
    const right = b[i]!
    if (typeof left === 'number' && typeof right === 'number') {
      if (left < right) return -1
      if (left > right) return 1
    } else if (typeof left === 'number') {
      return -1
    } else if (typeof right === 'number') {
      return 1
    } else if (left !== right) {
      return left < right ? -1 : 1
    }
  }
  if (a.length !== b.length) return a.length < b.length ? -1 : 1
  return 0
}

function normalizeServerOrigin(server: string | null | undefined): string | null {
  if (!server) return null
  try {
    const url = new URL(server.trim())
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return null
    return `${url.origin}/`
  } catch {
    return null
  }
}

export function resolveSafeDownloadUrl(
  server: string | null | undefined,
  downloadPath: string | null | undefined,
): string | null {
  const normalizedServer = normalizeServerOrigin(server)
  if (!normalizedServer || !downloadPath) return null
  const trimmed = downloadPath.trim()
  if (
    !trimmed.startsWith('/downloads/')
    || trimmed.includes('..')
    || trimmed.includes('\\')
    || trimmed.includes('?')
    || trimmed.includes('#')
  ) {
    return null
  }
  const artifactSegment = trimmed.slice('/downloads/'.length)
  if (!SAFE_ARTIFACT_ID_PATTERN.test(artifactSegment)) return null
  try {
    const base = new URL(normalizedServer)
    const resolved = new URL(trimmed, base)
    if (
      resolved.origin !== base.origin
      || !resolved.pathname.startsWith('/downloads/')
      || resolved.pathname.includes('..')
    ) {
      return null
    }
    return resolved.href
  } catch {
    return null
  }
}

export function evaluateDesktopUpdate(
  info: DesktopAppInfo,
  server: string,
  catalog: PublicDownloadItem[],
): DesktopUpdateEvaluation {
  const current = parseSemVer(info.version)
  if (!current || !info.platform || info.platform === 'unknown') {
    return { status: 'unavailable', latestVersion: null, minSupportedVersion: null, notes: null, downloadUrl: null }
  }

  const targetId = `desktop-${info.platform}`
  const item = catalog.find(entry => entry.id === targetId && entry.available)
  if (!item) {
    return { status: 'unavailable', latestVersion: null, minSupportedVersion: null, notes: null, downloadUrl: null }
  }

  const rawPath = typeof item.downloadPath === 'string' && item.downloadPath.trim()
    ? item.downloadPath
    : `/downloads/${item.id}`
  const downloadUrl = resolveSafeDownloadUrl(server, rawPath)
  if (!downloadUrl) {
    return { status: 'unavailable', latestVersion: null, minSupportedVersion: null, notes: null, downloadUrl: null }
  }

  const latestRaw = item.version?.trim() || null
  const minRaw = item.minSupportedVersion?.trim() || null
  const notes = item.notes?.trim() || null
  const latest = parseSemVer(latestRaw)
  const minSupported = parseSemVer(minRaw)

  if (minSupported && compareSemVer(current, minSupported) < 0) {
    return {
      status: 'required',
      latestVersion: latest ? latestRaw : minRaw,
      minSupportedVersion: minRaw,
      notes,
      downloadUrl,
    }
  }

  if (!latest) {
    return {
      status: 'unavailable',
      latestVersion: null,
      minSupportedVersion: minRaw,
      notes,
      downloadUrl,
    }
  }

  if (compareSemVer(latest, current) > 0) {
    return {
      status: 'available',
      latestVersion: latestRaw,
      minSupportedVersion: minRaw,
      notes,
      downloadUrl,
    }
  }

  return {
    status: 'up_to_date',
    latestVersion: latestRaw,
    minSupportedVersion: minRaw,
    notes,
    downloadUrl,
  }
}

function dismissKey(server: string, version: string): string {
  const normalized = normalizeServerOrigin(server) ?? server.trim()
  return `${normalized}::${version.trim()}`
}

function resolveStorage(): Pick<Storage, 'getItem' | 'setItem'> | null {
  const candidate = typeof window !== 'undefined' && window.localStorage
    ? window.localStorage
    : typeof globalThis !== 'undefined' && 'localStorage' in globalThis
      ? globalThis.localStorage
      : null
  if (candidate && typeof candidate.getItem === 'function' && typeof candidate.setItem === 'function') {
    return candidate
  }
  return null
}

function readDismissedMap(): Record<string, true> {
  const storage = resolveStorage()
  if (!storage) return {}
  try {
    const raw = storage.getItem(DISMISSED_STORAGE_KEY)
    if (!raw) return {}
    const parsed = JSON.parse(raw)
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    const result: Record<string, true> = {}
    for (const [key, value] of Object.entries(parsed)) {
      if (value === true) result[key] = true
    }
    return result
  } catch {
    return {}
  }
}

function writeDismissedMap(map: Record<string, true>): void {
  const storage = resolveStorage()
  if (!storage) return
  try {
    storage.setItem(DISMISSED_STORAGE_KEY, JSON.stringify(map))
  } catch { /* ignore storage quota or privacy mode errors */ }
}

export function isUpdateDismissed(server: string | null, version: string | null): boolean {
  if (!server || !version) return false
  const map = readDismissedMap()
  return map[dismissKey(server, version)] === true
}

export function dismissDesktopUpdate(): boolean {
  if (desktopUpdateState.status !== 'available') return false
  if (!desktopUpdateState.server || !desktopUpdateState.latestVersion) return false
  const map = readDismissedMap()
  map[dismissKey(desktopUpdateState.server, desktopUpdateState.latestVersion)] = true
  writeDismissedMap(map)
  desktopUpdateState.dismissed = true
  return true
}

export async function getDesktopAppInfo(): Promise<DesktopAppInfo | null> {
  if (!isDesktopShell()) return null
  if (cachedAppInfo) {
    desktopUpdateState.currentVersion = cachedAppInfo.version
    desktopUpdateState.platform = cachedAppInfo.platform
    return cachedAppInfo
  }
  const info = await invoke<DesktopAppInfo>('app_info')
  cachedAppInfo = info
  desktopUpdateState.currentVersion = info.version
  desktopUpdateState.platform = info.platform
  return info
}

export async function checkForDesktopUpdates(
  options?: { force?: boolean; now?: number },
): Promise<DesktopUpdateState> {
  if (!isDesktopShell()) return desktopUpdateState
  const force = options?.force === true
  const now = options?.now ?? Date.now()
  if (
    !force
    && desktopUpdateState.checkedAt !== null
    && now - desktopUpdateState.checkedAt < UPDATE_CHECK_INTERVAL_MS
  ) {
    return desktopUpdateState
  }
  if (inFlightCheck) return inFlightCheck

  const previousStatus = desktopUpdateState.status
  if (force) {
    desktopUpdateState.status = 'checking'
  }

  inFlightCheck = (async () => {
    try {
      const [info, session, catalog] = await Promise.all([
        getDesktopAppInfo(),
        sessionStatus(),
        api<PublicDownloadItem[]>('/v1/public/downloads', { networkOnly: true }),
      ])
      if (!info) return desktopUpdateState
      const server = session.server
      desktopUpdateState.server = server
      const result = evaluateDesktopUpdate(info, server, Array.isArray(catalog) ? catalog : [])
      desktopUpdateState.status = result.status
      desktopUpdateState.latestVersion = result.latestVersion
      desktopUpdateState.minSupportedVersion = result.minSupportedVersion
      desktopUpdateState.notes = result.notes
      desktopUpdateState.downloadUrl = result.downloadUrl
      desktopUpdateState.checkedAt = now
      desktopUpdateState.dismissed = result.status === 'available'
        ? isUpdateDismissed(server, result.latestVersion)
        : false
      return desktopUpdateState
    } catch {
      if (force) {
        desktopUpdateState.status = 'error'
      } else {
        desktopUpdateState.status = previousStatus
      }
      return desktopUpdateState
    } finally {
      inFlightCheck = null
    }
  })()

  return inFlightCheck
}

export async function openDesktopUpdateDownload(): Promise<boolean> {
  if (!isDesktopShell()) return false
  if (!desktopUpdateState.server || !desktopUpdateState.downloadUrl) return false
  try {
    const url = new URL(desktopUpdateState.downloadUrl)
    const validated = resolveSafeDownloadUrl(desktopUpdateState.server, url.pathname)
    if (!validated || validated !== desktopUpdateState.downloadUrl) return false
    await openExternal(validated)
    return true
  } catch {
    return false
  }
}

export function startDesktopUpdateMonitor(): () => void {
  if (!isDesktopShell()) return () => {}
  void checkForDesktopUpdates({ force: false })
  const timer = setInterval(() => {
    void checkForDesktopUpdates({ force: false })
  }, UPDATE_CHECK_INTERVAL_MS)
  return () => {
    clearInterval(timer)
  }
}

export function resetDesktopUpdateStateForTests(): void {
  cachedAppInfo = null
  inFlightCheck = null
  desktopUpdateState.status = 'idle'
  desktopUpdateState.currentVersion = null
  desktopUpdateState.platform = null
  desktopUpdateState.server = null
  desktopUpdateState.latestVersion = null
  desktopUpdateState.minSupportedVersion = null
  desktopUpdateState.notes = null
  desktopUpdateState.downloadUrl = null
  desktopUpdateState.dismissed = false
  desktopUpdateState.checkedAt = null
}
