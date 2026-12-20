import { ElMessageBox } from 'element-plus'

let nextConfirmation = 0

export async function confirmAction(message: string, title = '确认操作', destructive = false, confirmButtonText?: string, signal?: AbortSignal): Promise<boolean> {
  if (signal?.aborted) return false
  const cancelButtonClass = `app-confirm-cancel-${++nextConfirmation}`
  return new Promise<boolean>(resolve => {
    let settled = false
    let closing = false
    let observer: MutationObserver | undefined

    function finish(confirmed: boolean) {
      if (settled) return
      settled = true
      signal?.removeEventListener('abort', abort)
      window.removeEventListener('hashchange', abort)
      resolve(confirmed)
    }

    function cancel() {
      if (closing) return
      document.querySelector<HTMLButtonElement>(`button.${cancelButtonClass}`)?.click()
    }

    function abort() {
      finish(false)
      if (closing) return
      observer = new MutationObserver(cancel)
      observer.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] })
      cancel()
    }

    signal?.addEventListener('abort', abort, { once: true })
    window.addEventListener('hashchange', abort, { once: true })
    void ElMessageBox.confirm(message, title, {
      confirmButtonText: confirmButtonText ?? (destructive ? '确认删除' : '确认'),
      cancelButtonText: '取消',
      cancelButtonClass,
      type: destructive ? 'warning' : 'info',
      customClass: 'app-confirm-dialog',
      closeOnClickModal: false,
      // Element Plus closes without settling on hashchange. Handle it through the instance's cancel action.
      closeOnHashChange: false,
      showClose: false,
      beforeClose(_action, _instance, done) {
        closing = true
        observer?.disconnect()
        done()
      },
    }).then(() => finish(true), () => finish(false)).finally(() => observer?.disconnect())
  })
}

export async function promptName(title: string, initialValue: string): Promise<string | null> {
  try {
    const { value } = await ElMessageBox.prompt('请输入新名称', title, {
      inputValue: initialValue,
      inputPlaceholder: '名称',
      inputValidator: value => !!value.trim() || '请输入名称',
      confirmButtonText: '保存名称',
      cancelButtonText: '取消',
      customClass: 'app-confirm-dialog',
      closeOnClickModal: false,
      showClose: false,
    })
    return value.trim()
  } catch {
    return null
  }
}
