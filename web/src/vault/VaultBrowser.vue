<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue'
import { types, displayDate, diffLabels, diffStatus, type Item, type Draft, type Link, type Version, type State,
  type Page, type Audit, type Challenge, type VersionDiff } from './contracts'
import type { Session } from './session'
import VaultConsumer from './VaultConsumer.vue'
import VaultAgents from './VaultAgents.vue'
import VaultEditor from './VaultEditor.vue'
import VaultFields from './VaultFields.vue'
import VaultChallenge, { type Action } from './VaultChallenge.vue'

const { session, noteId } = defineProps<{ session: Session; noteId?: string }>()
const { busy, error, notice, conflict, request, run, write, recent } = session
type View = 'consumer' | 'agents' | 'list' | 'detail' | 'editor' | 'versions' | 'challenge' | 'audit' | 'links' | 'remove' | 'unlink'
const view = ref<View>(noteId ? 'links' : 'list')
const root = ref<HTMLElement>()
const state = ref<State>('active')
const items = ref<Item[]>([])
const item = ref<Item>()
const versions = ref<Version[]>([])
const diff = ref<VersionDiff>()
const links = ref<Link[]>([])
const unlink = ref<Link>()
const audit = ref<Audit[]>([])
const page = ref(1)
const total = ref(0)
const loaded = ref(false)
const filters = reactive({ query: '', folder: '', tag: '' })
const filtered = computed(() => !!(filters.query || filters.folder || filters.tag))
const challenge = ref<Challenge>()
const action = ref<Action>('change_passphrase')
const version = ref<number>()
const linkPath = '/notes/' + noteId + '/links'
let returnIndex = -1
// The panel focuses the recovery notice on entry. The first list response
// must not scroll it under the sticky header or steal focus from the reader.
let preserveEntryFocus = session.isolated.value && !noteId

function show(target: View, focus = '') {
  view.value = target
  error.value = ''
  conflict.value = false
  if (preserveEntryFocus) {
    preserveEntryFocus = false
    return
  }
  nextTick(() => {
    const button = focus ? root.value?.querySelector<HTMLElement>(focus) : null
    if (target !== 'editor' && target !== 'challenge') (button ?? root.value)?.focus()
  })
}
function back() {
  notice.value = ''
  if (noteId && view.value === 'list') show('links', '.vault-add')
  else if (view.value === 'challenge' && action.value === 'promote') show('versions', '.vault-back')
  else if (view.value === 'challenge' && action.value === 'change_passphrase') show('list', '.vault-change')
  else if (item.value && ['versions', 'editor', 'remove', 'challenge'].includes(view.value)) show('detail', '.vault-back')
  else {
    const dest = noteId ? 'links' : 'list'
    const button = view.value === 'editor' ? '.vault-add' : '.vault-entry:nth-child(' + (returnIndex + 1) + ')'
    item.value = undefined
    show(dest, button)
  }
}
async function loadLinks() {
  links.value = await request<Link[]>(linkPath)
  loaded.value = true
  show('links')
}
async function list(target = state.value, number = 1, reset = false) {
  const query = reset ? { query: '', folder: '', tag: '' } : { ...filters }
  const result = await request<Page<Item>>('/items/search', 'POST', {
    state: target, page: number, pageSize: 50, query: query.query || undefined,
    folder: query.folder || undefined, tag: query.tag || undefined,
  })
  Object.assign(filters, query)
  state.value = target
  page.value = number
  total.value = result.total
  items.value = result.items
  item.value = undefined
  loaded.value = true
  show('list')
}
async function loadAudit(number = 1) {
  const result = await request<Page<Audit>>('/audit?page=' + number + '&pageSize=50')
  audit.value = result.items
  total.value = result.total
  page.value = number
  item.value = undefined
  show('audit')
}
function filterBy(folder: string, tag: string) {
  Object.assign(filters, { folder, tag, query: '' })
  void run(() => list())
}
function reload() {
  void run(() => noteId ? loadLinks() : list(), !loaded.value)
}
function turn(number: number) {
  void run(() => view.value === 'audit' ? loadAudit(number) : list(state.value, number))
}
function open(id: string, index: number) {
  void run(async () => {
    const current = await request<Item>('/items/' + id)
    if (noteId && current.state !== 'active') {
      await loadLinks()
      error.value = '条目不可用。'
      return
    }
    returnIndex = index
    item.value = current
    show('detail')
  })
}
function link(id: string, remove = false) {
  if (!recent()) return
  void run(async () => {
    await write(linkPath + '/' + id, remove ? 'DELETE' : 'PUT')
    await loadLinks()
    notice.value = remove ? '已解除关联，条目仍在库中。' : '已关联，只在此私有侧栏显示。'
  })
}
function save(draft: Draft) {
  if (!recent()) return
  void run(async () => {
    const previous = item.value
    await write(previous ? '/items/' + previous.id : '/items', previous ? 'PATCH' : 'POST', draft, previous?.revision)
    await completed('已保存新版本。')
  })
}
function recycle(restore: boolean) {
  const selected = item.value
  if (!selected || !recent()) return
  void run(async () => {
    await write('/items/' + selected.id + (restore ? '/restore' : ''), restore ? 'POST' : 'DELETE',
      restore ? {} : undefined, selected.revision)
    await completed(restore ? '已恢复保管，不恢复旧调用授权。' : '已移入回收站。')
  })
}
async function completed(message: string) {
  // Discard the submitted form even when refreshing the list subsequently fails.
  show('list')
  loaded.value = false
  items.value = []
  item.value = undefined
  await list(state.value, 1, true)
  notice.value = message
}
function toggle(disable: boolean) {
  const selected = item.value
  if (!selected || !recent()) return
  void run(async () => {
    await write('/items/' + selected.id + (disable ? '/disable' : '/enable'), 'POST', undefined, selected.revision)
    await completed(disable ? '已停用，后台摘要授权已撤销。' : '已重新启用。后台摘要需重新授权。')
  })
}
function history() {
  void run(async () => {
    diff.value = undefined
    versions.value = await request<Version[]>('/items/' + item.value!.id + '/versions')
    show('versions', '.vault-back')
  })
}
function compare(base: number) {
  void run(async () => {
    diff.value = await request<VersionDiff>('/items/' + item.value!.id + '/versions/' + base + '/diff')
  })
}
function prepare(kind: Action, target?: number) {
  void run(async () => {
    const subject = kind === 'change_passphrase' ? {} : { itemId: item.value!.id, revision: item.value!.revision, version: target }
    challenge.value = await request<Challenge>('/challenges', 'POST', { action: kind, ...subject })
    action.value = kind
    version.value = target
    show('challenge')
  })
}
onMounted(() => {
  if (!busy.value) reload()
  else watch(busy, () => reload(), { once: true })
})
</script>

<template>
  <div ref="root" class="vault-stack" tabindex="-1" :aria-busy="busy">
    <button v-if="view !== 'consumer' && view !== 'agents' && (conflict || (!busy && error && (!loaded || view === 'detail')))" class="secondary-button" :disabled="busy" @click="reload">重新载入并放弃本页修改</button>
    <VaultConsumer v-if="view === 'consumer'" :session="session" :token="item"
      @back="show(item ? 'detail' : 'list', '.vault-consumer')" />
    <VaultAgents v-if="view === 'agents'" :session="session" @back="show('list', '.vault-agents')" />
    <template v-if="view === 'links'">
      <div class="vault-line">
        <strong>仅自己可见</strong>
        <button class="secondary-button vault-add" :disabled="busy" @click="run(() => list('active', 1, true))">添加关联</button>
      </div>
      <p v-if="!links.length && loaded">此笔记尚未关联机密。</p>
      <div>
        <div v-for="(row, index) in links" :key="row.itemId" class="vault-entry vault-line" tabindex="-1">
          <strong>{{ row.available ? row.title : '条目不可用' }}</strong>
          <button v-if="row.available" class="secondary-button" :disabled="busy" @click="open(row.itemId, index)">打开</button>
          <button class="text-button danger" :disabled="busy" @click="unlink = row; returnIndex = index; show('unlink')">解除</button>
        </div>
      </div>
      <small>关联不写入正文、分享、发布或修订。曾粘贴的明文可能仍在历史副本中，请先在签发方轮换。</small>
    </template>
    <template v-else-if="view === 'unlink' && unlink">
      <p>解除「{{ unlink.available ? unlink.title : '条目不可用' }}」与这篇笔记的关联？库条目将保留。</p>
      <div class="settings-actions">
        <button class="secondary-button" :disabled="busy" @click="back">取消</button>
        <button class="text-button danger" :disabled="busy" @click="link(unlink.itemId, true)">确认解除</button>
      </div>
    </template>
    <template v-if="!noteId && (view === 'list' || view === 'audit')">
      <nav class="settings-actions" aria-label="机密库视图">
        <button class="share-filter" :disabled="busy" :aria-pressed="view === 'list' && state === 'active'" @click="run(() => list('active', 1, true))">全部条目</button>
        <button class="share-filter" :disabled="busy" :aria-pressed="view === 'list' && state === 'trashed'" @click="run(() => list('trashed', 1, true))">回收站</button>
        <button class="share-filter" :disabled="busy" :aria-pressed="view === 'audit'" @click="run(() => loadAudit())">审计</button>
        <button v-if="view === 'list'" class="share-filter vault-consumer" :disabled="busy" @click="show('consumer')">后台摘要</button>
        <button v-if="view === 'list'" class="share-filter vault-agents" :disabled="busy" @click="show('agents')">Agent 与 CLI</button>
        <button v-if="view === 'list'" class="text-button vault-change" :disabled="busy" @click="prepare('change_passphrase')">更换库口令</button>
      </nav>
    </template>
    <template v-if="view === 'list'">
      <button v-if="noteId" class="text-button" :disabled="busy" @click="back">返回关联</button>
      <form class="vault-search" autocomplete="off" @submit.prevent="run(() => list())">
        <input v-model.trim="filters.query" aria-label="查找条目" placeholder="查找条目" :disabled="busy" />
        <input v-model.trim="filters.folder" aria-label="目录" placeholder="目录" :disabled="busy" />
        <input v-model.trim="filters.tag" aria-label="标签" placeholder="标签" :disabled="busy" />
        <button class="secondary-button" :disabled="busy">查找</button>
        <button v-if="filtered" class="text-button" type="button" :disabled="busy" @click="run(() => list(state, 1, true))">清空</button>
      </form>
      <div class="vault-line">
        <strong>{{ state === 'trashed' ? '回收站 · 最长保留 30 天' : noteId ? '选择条目' : '条目' }} · {{ total }}</strong>
        <button v-if="!noteId && state === 'active'" class="primary-button vault-add" :disabled="busy" @click="show('editor')">新建条目</button>
      </div>
      <p v-if="!items.length && loaded">{{ filtered ? '没有匹配的条目。' : state === 'trashed' ? '回收站为空。' : noteId ? '请先在个人设置的机密库中新建条目。' : '暂无条目。新建密码、API 令牌或安全文本。' }}</p>
      <div>
        <button v-for="(entry, index) in items" :key="entry.id" class="vault-entry vault-line"
          :disabled="busy || (!!noteId && links.some(row => row.itemId === entry.id))"
          @click="noteId ? link(entry.id) : open(entry.id, index)">
          <span class="settings-copy"><strong>{{ entry.title }}<span v-if="entry.disabledAt" class="vault-badge">已停用</span></strong>
            <small>{{ [types[entry.type], entry.folder, ...entry.tags.map(t => '#' + t)].filter(Boolean).join(' · ') }}</small>
          </span>
          <span>{{ noteId ? links.some(row => row.itemId === entry.id) ? '已关联' : '关联' : '第 ' + entry.version + ' 版 ›' }}</span>
        </button>
      </div>
    </template>
    <template v-else-if="view === 'audit'">
      <p v-if="!audit.length">尚无审计记录。</p>
      <div v-for="(event, index) in audit" :key="index" class="vault-entry">
        <div class="vault-line"><strong>{{ event.action }} · {{ event.result }}<template v-if="event.actor === 'cli'"> · CLI</template></strong>{{ displayDate(event.createdAt) }}</div>
        <small v-if="event.itemId">条目 {{ event.itemId }} {{ event.version ? ' · 第 ' + event.version + ' 版' : '' }}</small>
        <small v-if="event.noteId">笔记 {{ event.noteId }}</small>
        <small v-if="event.requestId">请求 {{ event.requestId }}</small>
        <small v-if="event.count > 1">共 {{ event.count }} 次</small>
      </div>
    </template>
    <div v-if="(view === 'list' || view === 'audit') && total > 50" class="settings-actions">
      <button class="secondary-button" :disabled="busy || page === 1" @click="turn(page - 1)">上一页</button>
      {{ page }} / {{ Math.ceil(total / 50) }}
      <button class="secondary-button" :disabled="busy || page * 50 >= total" @click="turn(page + 1)">下一页</button>
    </div>
    <template v-if="view === 'detail' && item">
      <div class="vault-line">
        <button class="text-button vault-back" :disabled="busy" @click="back">返回{{ noteId ? '关联' : '列表' }}</button>
        <strong>{{ types[item.type] }} · 第 {{ item.version }} 版</strong>
      </div>
      <h2>{{ item.title }}</h2>
      <div v-if="!noteId && (item.folder || item.tags.length)" class="settings-actions">
        <button v-if="item.folder" class="text-button" :disabled="busy" @click="filterBy(item.folder, '')">目录 · {{ item.folder }}</button>
        <button v-for="tag in item.tags" :key="tag" class="share-filter" :disabled="busy" @click="filterBy('', tag)">#{{ tag }}</button>
      </div>
      <template v-if="item.state === 'active'">
        <p v-if="item.disabledAt"><span class="vault-badge">已停用</span> 停用于 {{ displayDate(item.disabledAt) }}。仍可查看和编辑，后台摘要不能使用此条目。</p>
        <VaultFields :session="session" :item="item" />
        <div v-if="!noteId" class="settings-actions">
          <button class="primary-button" :disabled="busy" @click="show('editor')">编辑</button>
          <button class="secondary-button" :disabled="busy" @click="history">版本记录</button>
          <button v-if="item.type === 'token' && !item.disabledAt" class="secondary-button vault-consumer" :disabled="busy" @click="show('consumer')">授权后台摘要</button>
          <button class="secondary-button vault-toggle" :disabled="busy" @click="toggle(!item.disabledAt)">{{ item.disabledAt ? '重新启用' : '停用' }}</button>
          <button class="text-button danger" :disabled="busy" @click="show('remove')">移入回收站</button>
        </div>
      </template>
      <template v-else>
        <p v-if="item.deletedAt">删除于 {{ displayDate(item.deletedAt) }}。恢复不会重启旧调用授权。</p>
        <div class="settings-actions">
          <button class="secondary-button" :disabled="busy" @click="recycle(true)">恢复条目</button>
          <button class="text-button danger" :disabled="busy" @click="prepare('purge')">永久清除</button>
        </div>
      </template>
    </template>
    <template v-else-if="view === 'remove' && item">
      <p>将「{{ item.title }}」移入回收站？关联将不可用，30 天内可恢复。上游凭据仍需另行停用。</p>
      <div class="settings-actions">
        <button class="secondary-button" :disabled="busy" @click="back">取消</button>
        <button class="primary-button vault-danger" :disabled="busy" @click="recycle(false)">确认移入回收站</button>
      </div>
    </template>
    <template v-else-if="view === 'versions' && item">
      <button class="text-button vault-back" :disabled="busy" @click="back">返回详情</button>
      <h2>{{ item.title }} · 版本记录</h2>
      <p>最多保留 10 个旧版，替换后最长保留 90 天。</p>
      <div v-for="row in versions" :key="row.version" class="vault-line vault-entry">
        <strong>第 {{ row.version }} 版 · {{ displayDate(row.createdAt) }}</strong>
        <span v-if="row.version === item.version">当前</span>
        <template v-else>
          <button class="secondary-button vault-compare" :disabled="busy" @click="compare(row.version)">与当前版对比</button>
          <button class="secondary-button" :disabled="busy" @click="prepare('promote', row.version)">前滚为新版本</button>
        </template>
      </div>
      <section v-if="diff" aria-live="polite">
        <strong>第 {{ diff.baseVersion }} 版 → 第 {{ diff.targetVersion }} 版</strong>
        <small>只显示字段是否变化，不显示任何值。</small>
        <div v-for="row in diff.fields" :key="row.field" class="vault-line vault-entry">
          <span>{{ diffLabels[row.field] }}</span>
          <strong>{{ diffStatus[row.status] }}</strong>
        </div>
      </section>
    </template>
    <VaultEditor v-else-if="view === 'editor'" :item="item" :busy="busy" @save="save" @cancel="back" />
    <VaultChallenge v-else-if="view === 'challenge' && challenge" :key="challenge.challengeId"
      :session="session" :item="item" :action="action" :version="version" :challenge="challenge"
      @cancel="back" @renew="prepare(action, version)" :complete="() => completed('操作已完成。')" />
    <p v-if="busy" role="status">处理中…</p>
  </div>
</template>
