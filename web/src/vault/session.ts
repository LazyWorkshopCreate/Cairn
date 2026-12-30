import { onBeforeUnmount, onMounted, ref, type InjectionKey } from 'vue'
import { ApiError, onSessionExpired, performBrowserFetch } from '../api'
import { isDesktopShell } from '../platform'
import type { Consumer, Deadlines, Receipt, Status } from './contracts'

export function trustedOrigin(url: URL) {
  return url.protocol === 'https:' || (url.protocol === 'http:' &&
    ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname))
}

export class Rejection {
  constructor(readonly status: number, readonly code = '', readonly retry = 0) {}
}

// The authenticated workbench owns one tab lease. Panels own only their transient views. Never pass the handle through the router, store or general API retry path.
export function useVaultSession() {
  const phase = ref<Status['state'] | 'loading' | 'open' | 'blocked'>('loading')
  const isolated = ref(false)
  const busy = ref(false)
  const error = ref('')
  const notice = ref('')
  const verify = ref(false)
  const conflict = ref(false)
  const confirmed = ref(0)
  const generation = ref(0)
  let idle = 0
  let absolute = 0
  let handle = ''
  let timer: number | undefined
  let controller = new AbortController()
  let pendingKey = ''
  let consumerPending = false

  function clear(message = '', locked = false) {
    window.clearTimeout(timer)
    controller.abort()
    controller = new AbortController()
    generation.value++
    if (!locked) isolated.value = false
    handle = ''
    confirmed.value = idle = absolute = 0
    verify.value = busy.value = conflict.value = false
    phase.value = locked ? 'enabled' : 'blocked'
    error.value = message
    notice.value = ''
  }

  function lock() {
    const token = handle
    clear('', !!token)
    if (token) {
      void performBrowserFetch('/v1/vault/lock', {
        method: 'POST', body: '{}', keepalive: true, redirect: 'error', mode: 'same-origin',
        referrerPolicy: 'no-referrer', headers: { 'X-Vault-Session': token, 'Content-Type': 'application/json' },
      }).catch(() => { /* The local lease is already gone. Server expiry bounds disconnected sessions. */ })
    }
  }
  function valid() {
    if (handle && Date.now() >= Math.min(idle, absolute)) clear('授权已过期，请重新解锁。', true)
    return !!handle
  }
  function schedule() {
    window.clearTimeout(timer)
    if (valid()) timer = window.setTimeout(valid, Math.min(idle, absolute) - Date.now())
  }
  function deadlines(data: Deadlines) {
    idle = Date.parse(data.idleExpiresAt)
    absolute = Date.parse(data.expiresAt)
    confirmed.value = Date.parse(data.confirmedUntil)
    schedule()
  }
  function recent() {
    if (!valid()) return false
    if (confirmed.value > Date.now()) return true
    verify.value = true
    error.value = ''
    return false
  }

  async function request<T>(path: string, method = 'GET', body?: unknown, key?: string, revision?: number): Promise<T> {
    const { signal } = controller
    const started = Date.now()
    if (handle && !valid()) throw new Rejection(423)
    if (!handle && !['/status', '/setup-intents', '/enable', '/unlock'].includes(path)) throw new Rejection(423)
    const headers = new Headers()
    if (handle) headers.set('X-Vault-Session', handle)
    if (key) headers.set('Idempotency-Key', key)
    if (revision != null) headers.set('If-Match', '"' + revision + '"')
    if (body !== undefined) headers.set('Content-Type', 'application/json')
    const response = await performBrowserFetch('/v1/vault' + path, {
      method, signal, headers, mode: 'same-origin', redirect: 'error', referrerPolicy: 'no-referrer',
      body: JSON.stringify(body),
    })
    if (!response.ok) {
      const problem = await response.json().catch(() => null)
      signal.throwIfAborted()
      throw new Rejection(response.status, problem?.code, Number(response.headers.get('Retry-After')))
    }
    const result = response.status === 204 ? undefined : await response.json()
    signal.throwIfAborted()
    if (handle) {
      if (!valid()) throw new Rejection(423)
      if (path !== '/status') {
        idle = started + 300_000
        schedule()
      }
    }
    return result as T
  }

  async function write(path: string, method: string, body?: unknown, revision?: number) {
    const key = crypto.randomUUID()
    const { signal } = controller
    pendingKey = key
    try {
      const receipt = await request<Receipt>(path, method, body, key, revision)
      pendingKey = ''
      return receipt
    } catch (cause) {
      signal.throwIfAborted()
      // A proxy error can replace a committed write's response. Keep only the
      // operation key until the next authenticated receipt check.
      if (cause instanceof Rejection && cause.status >= 500) throw cause
      if (cause instanceof Rejection || cause instanceof ApiError) {
        pendingKey = ''
        throw cause
      }
      // A lost response must never cause a second mutation.
      if (!navigator.onLine) throw cause
      try {
        const receipt = await request<Receipt>('/receipts/' + key)
        pendingKey = ''
        return receipt
      } catch { throw cause }
    }
  }

  function failed(cause: unknown) {
    if (phase.value === 'loading') phase.value = 'blocked'
    const status = cause instanceof Rejection || cause instanceof ApiError ? cause.status : 0
    const code = cause instanceof Rejection ? cause.code : ''
    if (!status) clear('连接中断，已清除本页内容。请重新连接并核对操作结果。')
    else if (status === 401 || status === 403) clear('请通过管理 HTTPS 或本机直连重新登录工作台。')
    else if (status === 423) clear('本页已锁，请重新解锁。', true)
    else if (status === 503 && code === 'vault_unavailable') clear('机密库暂不可用。请在可信主机检查恢复进度及钥槽，切勿覆盖原密钥。')
    else if (status >= 500) clear(pendingKey
      ? '未能确认操作结果，请重新连接并解锁以核对回执，暂勿重复提交。'
      : '服务暂不可用，请稍后重新连接。')
    else if (code === 'confirmation_required') {
      confirmed.value = 0
      verify.value = true
    } else if ([409, 412, 428].includes(status)) {
      conflict.value = true
      error.value = '版本或状态已变化，未覆盖已有内容。请重新载入后核对。'
    } else if (status === 429) {
      const delay = cause instanceof Rejection && cause.retry
      error.value = delay ? '操作频繁，请在 ' + delay + ' 秒后再试。' : '操作频繁，请稍后再试。'
    } else if (status === 404) error.value = '对象不可用，请重新载入。'
    else error.value = code === 'invalid_credentials' ? '口令或启用码无效，请核对有效期和输入。' : '操作未完成，请检查输入、容量和确认有效期。'
  }

  async function run(action: () => Promise<void>, keepNotice = false) {
    if (busy.value) return
    const { signal } = controller
    busy.value = true
    error.value = ''
    if (!keepNotice) notice.value = ''
    conflict.value = false
    try { await action() }
    catch (cause) { if (!signal.aborted) failed(cause) }
    finally { if (!signal.aborted) busy.value = false }
  }

  async function authenticate(passphrase: string, setup?: { intentId: string; code: string }) {
    if (handle) {
      const status = await request<Status>('/confirm', 'POST', { passphrase })
      isolated.value = status.recoveryIsolated
      if (!status.unlocked) throw new Rejection(423)
      deadlines(status)
      verify.value = false
      notice.value = '已确认，请再次选择操作。'
      return
    }
    const lease = await request<Deadlines & { handle: string }>(setup ? '/enable' : '/unlock', 'POST', { ...setup, passphrase })
    handle = lease.handle
    deadlines(lease)
    if (!valid()) return
    phase.value = 'loading'
    await reconcile()
    if (valid()) phase.value = 'open'
  }

  async function consumerWrite(path: string, body: unknown) {
    consumerPending = true
    try {
      await request(path, 'POST', body)
    } catch (cause) {
      if (cause instanceof Rejection && cause.status < 500) consumerPending = false
      throw cause
    }
  }
  async function consumerStatus() {
    const state = await request<Consumer>('/consumers/deepseek')
    consumerPending = false
    return state
  }
  async function reconcile() {
    if (consumerPending) {
      const state = await consumerStatus()
      notice.value = '上次后台操作结果待核对。当前来源为 ' + state.source + '，请查看「后台摘要」。'
    }
    if (pendingKey) {
      try {
        const receipt = await request<Receipt>('/receipts/' + pendingKey)
        notice.value = '上次操作已完成 · ' + receipt.action
      } catch (cause) {
        if (!(cause instanceof Rejection && cause.status === 404)) throw cause
        notice.value = '未查到上次操作回执，请先核对列表和审计。'
      }
      pendingKey = ''
    }
  }

  function detach() {
    controller.abort()
    controller = new AbortController()
    verify.value = busy.value = conflict.value = false
    error.value = notice.value = ''
    phase.value = 'loading'
  }
  function connect() {
    if (isDesktopShell() || window.top !== window || !trustedOrigin(new URL(location.href))) {
      clear('请在独立浏览器打开管理 HTTPS 或本机直连回环地址。')
      return
    }
    if (!navigator.onLine) return offline()
    phase.value = 'loading'
    void run(async () => {
      const status = await request<Status>('/status')
      isolated.value = status.recoveryIsolated
      if (handle && !status.unlocked) throw new Rejection(423)
      if (handle) {
        deadlines(status)
        if (valid()) await reconcile()
      }
      phase.value = valid() ? 'open' : status.state
    })
  }
  function offline() { clear('当前离线，已清除本页内容。请联网后重新连接。') }
  function resume() {
    if (document.hidden || phase.value !== 'open' || !valid()) return
    void run(async () => {
      const status = await request<Status>('/status')
      isolated.value = status.recoveryIsolated
      if (!status.unlocked) throw new Rejection(423)
      deadlines(status)
    })
  }
  const unsubscribe = onSessionExpired(() => clear('工作台会话已失效，请重新登录。'))
  onMounted(() => {
    window.addEventListener('offline', offline)
    window.addEventListener('pagehide', lock)
    document.addEventListener('visibilitychange', resume)
  })
  onBeforeUnmount(() => {
    unsubscribe()
    window.removeEventListener('offline', offline)
    window.removeEventListener('pagehide', lock)
    document.removeEventListener('visibilitychange', resume)
    lock()
  })
  return { isolated, consumerWrite, consumerStatus, phase, busy, error, notice, conflict, verify, confirmed, generation, detach, connect, authenticate,
    valid, recent, run, request, write, lock }
}
export type Session = ReturnType<typeof useVaultSession>
export const vaultKey: InjectionKey<Session> = Symbol('vault')
