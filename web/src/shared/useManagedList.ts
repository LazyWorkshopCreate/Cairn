import { computed, ref, watch, type Ref } from 'vue'
import { layoutState } from '../mobile/layout'

export type ManagedSearchFields<T> = (row: T) => (string | number | null | undefined)[]

export function useManagedList<T>(rows: Ref<T[]>, search?: ManagedSearchFields<T>) {
  const query = ref('')
  const page = ref(1)
  const pageSize = computed(() => layoutState.level === 'compact' ? 10 : 20)
  const matching = computed(() => {
    const keyword = query.value.trim().toLowerCase()
    if (!keyword || !search) return rows.value
    const terms = keyword.split(/\s+/)
    return rows.value.filter(row => {
      const text = search(row).join(' ').toLowerCase()
      return terms.every(term => text.includes(term))
    })
  })
  const count = computed(() => matching.value.length)
  const visible = computed(() => matching.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))
  watch([pageSize, query], () => { page.value = 1 })
  watch(count, () => { page.value = Math.min(page.value, Math.max(1, Math.ceil(count.value / pageSize.value))) })
  return { visible, query, count, page, pageSize }
}
