import { onMounted, ref, shallowRef, watch } from 'vue'
import { api } from '../api'
import { errorText } from '../desktop/errors'
import { useManagedList, type ManagedSearchFields } from './useManagedList'

interface ManagedBatch<T> { size: number; key: (row: T) => string }
interface ManagedListOptions<T> {
  search?: ManagedSearchFields<T>
  batch?: ManagedBatch<T>
  formatError?: (cause: unknown) => string
  enabled?: () => boolean
}

export async function listManagedRows<T>(path: string, batch?: ManagedBatch<T>): Promise<T[]> {
  const first = await api<T[]>(path)
  if (!batch || first.length < batch.size) return first
  const rows = new Map(first.map(row => [batch.key(row), row]))
  for (let offset = first.length; ; ) {
    const next = await api<T[]>(`${path}?offset=${offset}`)
    const previousCount = rows.size
    for (const row of next) rows.set(batch.key(row), row)
    if (next.length < batch.size || rows.size === previousCount) return [...rows.values()]
    offset += next.length
  }
}

export function useManagedRows<T>(path: string, options?: ManagedListOptions<T>) {
  const rows = shallowRef<T[]>([])
  const busy = ref(false)
  const error = ref('')
  const list = useManagedList(rows, options?.search)

  async function load() {
    rows.value = await listManagedRows(path, options?.batch)
  }

  async function run(action: () => Promise<void>, handleFieldError?: (cause: unknown) => Promise<boolean>) {
    if (busy.value) return
    busy.value = true
    error.value = ''
    try { await action() }
    catch (cause) {
      if (!await handleFieldError?.(cause))
        error.value = options?.formatError?.(cause) ?? errorText(cause, '操作失败。')
    }
    finally { busy.value = false }
  }

  onMounted(() => {
    if (options?.enabled) watch(options.enabled, enabled => {
      if (enabled) void run(load)
    }, { immediate: true })
    else void run(load)
  })
  return { ...list, rows, busy, error, load, run }
}
