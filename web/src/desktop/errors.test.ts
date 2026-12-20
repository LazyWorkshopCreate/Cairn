import { describe, expect, it } from 'vitest'
import { errorText } from './errors'

describe('errorText', () => {
  it('keeps the message of a rejected IPC command', () => {
    // 桌面壳的 IPC 命令签名是 `Result<T, String>`，拒绝时拿到的是字符串；
    // 早期实现用 `cause instanceof Error` 判断，真实原因被兜底文案覆盖。
    expect(errorText('服务端未注册桌面客户端（cairn-desktop）', '设备授权失败，请重试。'))
      .toBe('服务端未注册桌面客户端（cairn-desktop）')
  })

  it('keeps Error messages in the browser build', () => {
    expect(errorText(new Error('会话已过期'), '登录失败，请重试。')).toBe('会话已过期')
  })

  it('accepts objects that only carry a message field', () => {
    expect(errorText({ message: '磁盘已满' }, '导出失败。')).toBe('磁盘已满')
  })

  it('falls back when nothing usable is available', () => {
    expect(errorText('', '操作失败，请重试。')).toBe('操作失败，请重试。')
    expect(errorText(new Error('  '), '操作失败，请重试。')).toBe('操作失败，请重试。')
    expect(errorText(undefined, '操作失败，请重试。')).toBe('操作失败，请重试。')
    expect(errorText({ message: 42 }, '操作失败，请重试。')).toBe('操作失败，请重试。')
  })

  it('has a default fallback for call sites that only pass the cause', () => {
    expect(errorText(null)).toBe('操作失败，请重试。')
  })
})
