<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { labels, type Item, type Field } from './contracts'
import type { Session } from './session'

const { session, item } = defineProps<{ session: Session; item: Item }>()
const { busy, verify, confirmed, notice, error } = session
const shown = ref<Field>()
const pending = ref<Field>()
const value = ref('')
let clipboard = ''
let until = 0
let timer: number | undefined
let attempt = 0
const canCopy = window.isSecureContext && !!navigator.clipboard?.writeText

function hide() {
  attempt++
  window.clearTimeout(timer)
  shown.value = pending.value = undefined
  clipboard = value.value = ''
}
function active(id: number) {
  return id === attempt && !document.hidden && session.valid() && Date.now() < until
}
async function copy(id: number, field: Field, retry: boolean) {
  if (!active(id) || Date.now() >= confirmed.value) return hide()
  try {
    await navigator.clipboard.writeText(clipboard)
    if (!active(id)) return
    hide()
    notice.value = '已复制' + labels[field] + '。'
  } catch {
    if (!active(id)) return
    if (!retry && Date.now() < confirmed.value) pending.value = field
    else {
      hide()
      error.value = '浏览器拒绝复制。可另行选择短时显示。'
    }
  }
}
function act(field: Field, action: 'copy' | 'reveal') {
  if (pending.value === field && action === 'copy') {
    void session.run(() => copy(attempt, field, true))
    return
  }
  hide()
  if (!session.recent()) return
  const id = attempt
  void session.run(async () => {
    const data = await session.request<{ value: string; expiresAt: string }>('/items/' + item.id + '/field-actions',
      'POST', { version: item.version, field, action })
    until = Math.min(Date.now() + 20_000, Date.parse(data.expiresAt), action === 'copy' ? confirmed.value : Infinity)
    if (!active(id)) return
    timer = window.setTimeout(hide, until - Date.now())
    if (action === 'reveal') {
      value.value = data.value
      shown.value = field
    } else {
      clipboard = data.value
      await copy(id, field, false)
    }
  })
}
watch(verify, hide, { flush: 'sync' })
document.addEventListener('visibilitychange', hide)
onBeforeUnmount(() => {
  hide()
  document.removeEventListener('visibilitychange', hide)
})
</script>

<template>
  <div v-for="field in item.fields" :key="field" class="vault-field">
    <div class="vault-line">
      <strong>{{ labels[field] }}</strong>
      <button v-if="shown === field" class="text-button" @click="hide">隐藏</button>
      <button v-else class="text-button" :disabled="busy" @click="act(field, 'reveal')">显示</button>
      <button class="secondary-button" :disabled="busy || !canCopy" @click="act(field, 'copy')">
        {{ pending === field ? '再次点击以复制' : '复制' }}
      </button>
    </div>
    <div class="vault-value">{{ shown === field ? value : '••••••••' }}</div>
  </div>
  <small>{{ canCopy ? '剪贴板历史和同步由系统管理。' : '当前环境不支持安全复制。' }}显示最多 20 秒。</small>
</template>
