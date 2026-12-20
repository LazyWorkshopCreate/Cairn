// @vitest-environment happy-dom
import { expect, it, vi } from 'vitest'
import { confirmAction } from './dialog'

const promptWith = (title: string) => [...document.querySelectorAll('.app-confirm-dialog')]
  .find(prompt => prompt.querySelector('.el-message-box__title')?.textContent === title)

it.each([false, true])('cancels one real message box without closing the other (abort during mount: %s)', async early => {
  const controller = new AbortController()
  const first = confirmAction('First action', 'First confirmation', false, undefined, controller.signal)
  const second = confirmAction('Second action', 'Second confirmation', false, 'Continue')
  if (!early) await vi.waitFor(() => expect(promptWith('First confirmation')?.querySelector('button')).toBeTruthy())
  controller.abort()
  await expect(first).resolves.toBe(false)
  await vi.waitFor(() => expect(promptWith('First confirmation')).toBeUndefined())
  const confirm = promptWith('Second confirmation')?.querySelector<HTMLButtonElement>('button.el-button--primary')
  expect(confirm?.textContent?.trim()).toBe('Continue')
  confirm!.click()
  await expect(second).resolves.toBe(true)
  await vi.waitFor(() => expect(promptWith('Second confirmation')).toBeUndefined())
})

it('does not open a message box for an already canceled action', async () => {
  const result = confirmAction('Canceled action', 'Canceled confirmation', false, undefined, AbortSignal.abort())
  await expect(result).resolves.toBe(false)
  expect(promptWith('Canceled confirmation')).toBeUndefined()
})

it('settles the real message box on fragment navigation', async () => {
  const result = confirmAction('Old action', 'Fragment confirmation')
  await vi.waitFor(() => expect(promptWith('Fragment confirmation')).toBeTruthy())
  window.dispatchEvent(new HashChangeEvent('hashchange'))
  await expect(result).resolves.toBe(false)
  await vi.waitFor(() => expect(promptWith('Fragment confirmation')).toBeUndefined())
})
