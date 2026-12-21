import { invoke } from '@tauri-apps/api/core'
import { ref } from 'vue'
import { isDesktopShell } from '../platform'
import type { ApiRequestInit } from '../api'
import type { DesktopAccessStatus } from './session'

export interface DesktopResponsePayload {
  status: number
  headers: Record<string, string>
  body: number[]
  responseSource: 'network' | 'localPending' | 'offlineFallback' | 'queuedLocalWrite'
}

/** 缓存命中保留当前网络状态，直到服务端实际响应。 */
const offline = ref(false)
const queuedWrites = new WeakSet<Response>()

export function updateDesktopConnectivity(status: DesktopAccessStatus): void {
  offline.value = status === 'network_offline' || status === 'lease_expired'
}

export function onlineOnlyDesktopPath(path: string): boolean {
  return /^\/v1\/(?:tasks|projects|analytics|sites)(?:[/?]|$)/.test(path)
    || /^\/v1\/workspaces\/[^/]+\/sync\/manifest(?:[?]|$)/.test(path)
}

export function desktopOffline(): boolean {
  return offline.value
}

/** 读取并清空「本次保存写到了本地队列」的标记。 */
export function consumeLocalWrite(response: Response): boolean {
  return queuedWrites.delete(response)
}

export function desktopIpcAvailable(): boolean {
  return isDesktopShell()
    && typeof (window as Window & { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__ !== 'undefined'
}

function headerMap(init?: RequestInit): Record<string, string> {
  const result: Record<string, string> = {}
  new Headers(init?.headers).forEach((value, key) => { result[key] = value })
  return result
}

async function requestBytes(init?: RequestInit): Promise<number[]> {
  const body = init?.body
  if (!body) return []
  if (typeof body === 'string') return Array.from(new TextEncoder().encode(body))
  if (body instanceof ArrayBuffer) return Array.from(new Uint8Array(body))
  if (ArrayBuffer.isView(body)) {
    return Array.from(new Uint8Array(body.buffer, body.byteOffset, body.byteLength))
  }
  if (typeof Blob !== 'undefined' && body instanceof Blob) {
    return Array.from(new Uint8Array(await body.arrayBuffer()))
  }
  if (typeof URLSearchParams !== 'undefined' && body instanceof URLSearchParams) {
    return Array.from(new TextEncoder().encode(body.toString()))
  }
  return []
}

async function serializeBody(init?: RequestInit): Promise<{ headers: Record<string, string>; body: number[] }> {
  const headers = headerMap(init)
  const rawBody = init?.body
  if (typeof FormData !== 'undefined' && rawBody instanceof FormData) {
    // FormData 只有在构造 Request 时才会生成带 boundary 的 multipart 字节流；
    // 直接把对象交给 IPC 会得到空 body，导致桌面端上传的内容无法送达。
    const encoded = new Request('http://localhost/', { method: 'POST', body: rawBody })
    const contentType = encoded.headers.get('content-type')
    if (contentType) headers['content-type'] = contentType
    return { headers, body: Array.from(new Uint8Array(await encoded.arrayBuffer())) }
  }
  return { headers, body: await requestBytes(init) }
}

function toResponse(payload: DesktopResponsePayload): Response {
  const headers = new Headers(payload.headers ?? {})
  const bytes = new Uint8Array(payload.body ?? [])
  const bodyAllowed = ![204, 205, 304].includes(payload.status)
  return new Response(bodyAllowed ? bytes : null, { status: payload.status, headers })
}

/**
 * 桌面端传输层（§9.1）：所有请求经 Tauri IPC 交给 Rust，由 Rust 附带设备令牌
 * 并校验 /v1/ 白名单；令牌不进入 WebView。返回真正的 Response，
 * 因此现有 api()/raw() 调用点无需改造。
 *
 * 断网时 Rust 会用本地 SQLite/Blob 回答 GET（§4.2）；PUT 落到本地 outbox，
 * 联网后由同步引擎写回（§7.2）。两者对前端都是同一形状的响应。
 */
export async function desktopRaw(path: string, init?: ApiRequestInit): Promise<Response> {
  const method = init?.method?.toUpperCase() ?? 'GET'
  // IPC 无法中途取消。已离开的读取不得再改变客户端的联网状态，已提交的写入仍需处理结果。
  const readSignal = method === 'GET' || method === 'HEAD' ? init?.signal : undefined
  readSignal?.throwIfAborted()
  const { headers, body } = await serializeBody(init)
  if (offline.value && onlineOnlyDesktopPath(path)) {
    throw new Error('此功能需要连接 Cairn 服务端。')
  }
  const payload = await invoke<DesktopResponsePayload>('api_request', { method, path, headers, body, networkOnly: init?.networkOnly === true })
  readSignal?.throwIfAborted()
  if (payload.responseSource === 'network') offline.value = false
  else if (payload.responseSource === 'offlineFallback' || payload.responseSource === 'queuedLocalWrite') offline.value = true
  const response = toResponse(payload)
  if (payload.responseSource === 'queuedLocalWrite' && response.ok) queuedWrites.add(response)
  return response
}

export async function resolveDesktopSaveConflict(
  target: { workspaceId: string; nodeId: string; conflictId: string | null; path: string; etag: string },
  draft: string,
  overwrite: boolean,
): Promise<Response> {
  return toResponse(await invoke<DesktopResponsePayload>('resolve_save_conflict', { target, draft, overwrite }))
}

export async function openExternal(url: string): Promise<void> {
  await invoke('open_external', { url })
}

export async function saveExport(path: string, bytes: Uint8Array): Promise<void> {
  await invoke('save_export', bytes, { headers: { 'x-cairn-export-name': encodeURIComponent(path) } })
}
