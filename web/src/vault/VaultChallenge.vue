<script setup lang="ts">
import { nextTick, ref } from 'vue'
import { displayDate, validPhrase, type Challenge, type Item } from './contracts'
import type { Session } from './session'

export type Action = 'promote' | 'purge' | 'change_passphrase'
const { session, action, item, version, challenge, complete } = defineProps<{
  complete: () => Promise<void>; session: Session; action: Action; item?: Item; version?: number; challenge: Challenge
}>()
const emit = defineEmits<{ cancel: []; renew: [] }>()
const { busy, error } = session
const phrase = ref('')
const next = ref('')
const repeat = ref('')
const input = ref<HTMLInputElement>()
const titles = { promote: '前滚为新版本', purge: '永久清除', change_passphrase: '更换库口令' }
const submitted = ref(false)

function submit() {
  if (action === 'change_passphrase' && (!validPhrase(next.value) || next.value !== repeat.value)) {
    error.value = '请两次输入相同的 15–128 字符新口令。'
    return
  }
  if (Date.now() >= Date.parse(challenge.expiresAt)) {
    submitted.value = true
    error.value = '确认已过期，请重新申请。'
    phrase.value = next.value = repeat.value = ''
    return
  }
  void session.run(async () => {
    const proof = { challengeId: challenge.challengeId, passphrase: phrase.value }
    const newPassphrase = next.value
    phrase.value = next.value = repeat.value = ''
    submitted.value = true
    if (action === 'change_passphrase') {
      await session.request('/change-passphrase', 'POST', { ...proof, newPassphrase })
      session.lock()
      session.notice.value = '口令已更换，请重新解锁。'
    } else if (item) {
      const path = action === 'purge' ? '/purge' : '/versions/' + version + '/promote'
      await session.write('/items/' + item.id + path, 'POST', proof, item.revision)
      await complete()
    }
  })
}
nextTick(() => input.value?.focus())
</script>

<template>
  <form class="vault-stack" autocomplete="off" @submit.prevent="submit">
    <h2>{{ titles[action] }} {{ item?.title }}</h2>
    <p v-if="action === 'promote'">将第 {{ version }} 版的完整内容作为新版本，替代当前第 {{ item?.version }} 版。请核对上游凭据有效性。</p>
    <p v-else-if="action === 'purge'">永久删除此条目的所有在线版本和笔记关联，无法撤销。已有备份和外部副本仍可能保留。</p>
    <p v-else>更换后所有标签页需重新解锁。请独立保管新口令。</p>
    <template v-if="!submitted">
      <small>本次确认有效至 {{ displayDate(challenge.expiresAt) }}</small>
      <label>当前库口令<input ref="input" v-model="phrase" type="password" autocomplete="off" required /></label>
      <template v-if="action === 'change_passphrase'">
        <label>新库口令（15–128 字符）<input v-model="next" type="password" autocomplete="off" required /></label>
        <label>重复新口令<input v-model="repeat" type="password" autocomplete="off" required /></label>
      </template>
    </template>
    <div class="settings-actions">
      <button v-if="submitted" type="button" class="secondary-button" :disabled="busy" @click="emit('renew')">重新申请确认</button>
      <button v-else class="primary-button" :class="{ 'vault-danger': action === 'purge' }" :disabled="busy">确认{{ titles[action] }}</button>
      <button type="button" class="secondary-button" :disabled="busy" @click="emit('cancel')">取消</button>
    </div>
  </form>
</template>
