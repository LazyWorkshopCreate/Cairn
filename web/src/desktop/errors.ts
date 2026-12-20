/**
 * 取出可以直接展示给用户的错误文案。
 *
 * 桌面壳的 IPC 命令签名是 `Result<T, String>`，Tauri 拒绝 Promise 时传回的是**字符串**
 * 而不是 `Error` 实例，所以 `cause instanceof Error` 在桌面模式下永远为假，真实原因
 * （HTTP 状态码、数据库错误、路径校验失败等）会被兜底文案整段覆盖，用户只能看到
 * 「操作失败，请重试」。浏览器模式下 `api()` 抛出的仍是 `Error`，两种形态都要处理。
 */
export function errorText(cause: unknown, fallback = '操作失败，请重试。'): string {
  if (typeof cause === 'string') return cause.trim() || fallback
  if (cause instanceof Error) return cause.message.trim() || fallback
  if (typeof cause === 'object' && cause !== null) {
    const message = (cause as { message?: unknown }).message
    if (typeof message === 'string' && message.trim()) return message
  }
  return fallback
}
