<script setup lang="ts">
import { computed, nextTick, reactive, ref } from 'vue'
import { labels, types, type Draft, type Field, type Item, type Kind } from './contracts'

const { item, busy } = defineProps<{ item?: Item; busy: boolean }>()
const emit = defineEmits<{ save: [draft: Draft]; cancel: [] }>()
const fields: Record<Kind, Field[]> = { password: ['password', 'username', 'url', 'notes'], token: ['token', 'notes'], text: ['text'] }
const draft = reactive<Draft>({ type: item?.type ?? 'password', title: item?.title ?? '', folder: item?.folder ?? '', fields: {}, tags: [] })
const tags = ref(item?.tags.join('，') ?? '')
const replacing = reactive(new Set<Field>())
const tab = ref<'content' | 'organization'>('content')
const error = ref('')
const root = ref<HTMLElement>()
const current = computed(() => fields[draft.type])
function toggle(field: Field) {
  if (replacing.delete(field)) delete draft.fields[field]
  else {
    replacing.add(field)
    draft.fields[field] = ''
    focus(field)
  }
}
function focus(name: string) {
  nextTick(() => root.value?.querySelector<HTMLElement>('[data-input="' + name + '"]')?.focus())
}
function invalid(name: string, message: string) {
  tab.value = name === 'tags' || name === 'folder' ? 'organization' : 'content'
  error.value = message
  focus(name)
}
function save() {
  error.value = ''
  const title = draft.title.trim()
  if (!title || [...title].length > 120) return invalid('title', '请输入 1–120 字符的标题。')
  if ((!item || replacing.has(draft.type)) && !draft.fields[draft.type]) return invalid(draft.type, '请填写' + labels[draft.type] + '。')
  const folder = draft.folder.trim()
  if ([...folder].length > 120) return invalid('folder', '目录最多 120 个字符。')
  draft.tags = [...new Set(tags.value.split(/[,，]/).map(tag => tag.trim()).filter(Boolean))]
  if (draft.tags.length > 10 || draft.tags.some(tag => [...tag].length > 40)) return invalid('tags', '最多 10 个标签，每个不超过 40 字符。')
  const data = { ...draft, title, folder }
  if (new TextEncoder().encode(JSON.stringify(data)).length > 65536) {
    const longest = current.value.reduce((a, b) => (draft.fields[a]?.length ?? 0) > (draft.fields[b]?.length ?? 0) ? a : b)
    return invalid(data.folder.length > (draft.fields[longest]?.length ?? 0) ? 'folder' : longest, '条目超过 64 KiB，请缩短内容。')
  }
  emit('save', data)
}
focus('title')
</script>

<template>
  <form ref="root" autocomplete="off" class="vault-stack" @submit.prevent="save" @keydown.esc.stop.prevent="!busy && emit('cancel')">
    <h2>{{ item ? '编辑并创建新版本' : '新建条目' }}</h2>
    <div class="settings-actions">
      <button type="button" class="share-filter" :aria-pressed="tab === 'content'" @click="tab = 'content'">内容</button>
      <button type="button" class="share-filter" :aria-pressed="tab === 'organization'" @click="tab = 'organization'">组织</button>
    </div>
    <fieldset :disabled="busy" class="vault-stack">
      <template v-if="tab === 'content'">
        <label>标题<input v-model="draft.title" data-input="title" autocomplete="off" /></label>
        <label>类型<select v-model="draft.type" :disabled="!!item" @change="draft.fields = {}; replacing.clear()">
          <option v-for="(name, key) in types" :key="key" :value="key">{{ name }}</option>
        </select></label>
        <div v-for="field in current" :key="field">
          <div class="vault-line">
            <label :for="'vault-' + field">{{ labels[field] }}{{ field === draft.type ? '（必填）' : '' }}</label>
            <button v-if="item" type="button" class="text-button" @click="toggle(field)">
              {{ replacing.has(field) ? '保留原值' : item.fields.includes(field) ? '替换' : '添加' }}
            </button>
          </div>
          <template v-if="!item || replacing.has(field)">
            <textarea v-if="field === 'text' || field === 'notes'" :id="'vault-' + field" v-model="draft.fields[field]"
              :data-input="field" autocomplete="off" class="vault-mask" rows="5" />
            <input v-else :id="'vault-' + field" v-model="draft.fields[field]" :data-input="field" type="password" autocomplete="off" />
          </template>
        </div>
        <small v-if="item">未替换的字段保留原值。替换可选字段时留空即移除。请另行在签发方停用旧凭据。</small>
      </template>
      <template v-else>
        <label>目录<input v-model="draft.folder" data-input="folder" placeholder="可选，单层目录" autocomplete="off" /></label>
        <label>标签<input v-model="tags" data-input="tags" placeholder="以逗号分隔，最多 10 个" autocomplete="off" /></label>
      </template>
    </fieldset>
    <footer class="vault-footer">
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <div class="settings-actions">
        <button class="primary-button" :disabled="busy">保存</button>
        <button type="button" class="secondary-button" :disabled="busy" @click="emit('cancel')">取消</button>
      </div>
    </footer>
  </form>
</template>
