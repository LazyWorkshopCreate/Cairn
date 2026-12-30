<script setup lang="ts">
import { computed, ref } from 'vue'
import { ElDialog } from 'element-plus'
import { api, type FileNode } from './api'
import { canHaveChildNodes } from './workbench/fileKind'
import { confirmAction } from './dialog'
import { errorText } from './desktop/errors'
import { isDesktopShell, resolveServerUrl } from './platform'
import { sessionStatus } from './desktop/session'
import { canToggleShare, shareStatus, useShareExpiry } from './shared/shareState'
import { layoutState } from './mobile/layout'
import ShareEditDialog from './ShareEditDialog.vue'
import type { ShareLinkRecord } from './shared/shareTypes'

const isCompact = computed(() => layoutState.level === 'compact')

type ShareLink = ShareLinkRecord

const visible = ref(false)
const node = ref<FileNode | null>(null)
const workspaceId = ref('')
const currentWorkspaceName = ref('')
const targetName = ref('')
const links = ref<ShareLink[]>([])
const shareTime = useShareExpiry(() => visible.value ? links.value : [])
const durationHours = ref('168')
const accessCode = ref('')
const label = ref('')
const includeSubpages = ref(false)
const editingLink = ref<ShareLink | null>(null)
const busy = ref(false)
const error = ref('')
const message = ref('')

function endpoint() {
  const base = '/v1/workspaces/' + workspaceId.value
  return node.value ? base + '/files/nodes/' + node.value.id + '/shares' : base + '/shares'
}

const desktop = isDesktopShell()
const desktopServerOrigin = ref('')
async function ensureDesktopOrigin() {
  if (!desktop || desktopServerOrigin.value) return desktopServerOrigin.value
  try { desktopServerOrigin.value = (await sessionStatus()).server || '' }
  catch { /* ignore when session status is unavailable */ }
  return desktopServerOrigin.value
}
function absoluteUrl(path: string) { return resolveServerUrl(path, desktop ? desktopServerOrigin.value : null) }
let showController: AbortController | null = null
let showSeq = 0
async function show(target: FileNode | null, workspace: string, workspaceName?: string) {
  showController?.abort()
  const controller = new AbortController()
  showController = controller
  const seq = ++showSeq
  node.value = target
  currentWorkspaceName.value = workspaceName ?? ''
  targetName.value = target?.name ?? workspaceName ?? '整个知识空间'
  workspaceId.value = workspace
  links.value = []
  error.value = ''; message.value = ''
  accessCode.value = ''; label.value = ''; durationHours.value = '168'; includeSubpages.value = false
  editingLink.value = null
  visible.value = true
  busy.value = true
  try {
    if (desktop) await ensureDesktopOrigin()
    if (seq !== showSeq || controller.signal.aborted) return
    const result = await api<ShareLink[]>(endpoint(), { signal: controller.signal })
    if (seq !== showSeq || controller.signal.aborted) return
    links.value = result
  }
  catch (cause) {
    if (seq !== showSeq || controller.signal.aborted) return
    error.value = errorText(cause, '无法载入分享记录。')
  }
  finally {
    if (seq === showSeq) busy.value = false
  }
}

async function create() {
  if (!workspaceId.value || busy.value) return
  error.value = ''; message.value = ''; busy.value = true
  try {
    const link = await api<ShareLink>(endpoint(), { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ accessCode: accessCode.value || null,
        durationHours: durationHours.value ? Number(durationHours.value) : null,
        includeSubpages: !node.value || includeSubpages.value,
        label: label.value.trim() }) })
    links.value.unshift(link)
    accessCode.value = ''
    label.value = ''
    message.value = '分享链接已创建。'
  } catch (cause) { error.value = errorText(cause, '创建分享失败。') }
  finally { busy.value = false }
}

function edit(link: ShareLink) {
  editingLink.value = link
}

function onShareUpdated(updated: ShareLink) {
  links.value = links.value.map(item => item.id === updated.id ? { ...item, ...updated } : item)
  message.value = '分享设置已更新。'
}

async function changeState(link: ShareLink, state: 'active' | 'paused' | 'disabled') {
  if (state !== 'disabled' && !canToggleShare(link)) return
  if (state === 'disabled' && !await confirmAction('禁用后无法重新启用，此链接和已有访问会立即失效。确定禁用吗？', '禁用分享', true, '确认禁用')) return
  error.value = ''; message.value = ''; busy.value = true
  try {
    const updated = await api<ShareLink>(`/v1/shares/${link.id}/state`, {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state }) })
    links.value = links.value.map(item => item.id === link.id ? updated : item)
    message.value = state === 'active' ? '分享已恢复。' : state === 'paused' ? '分享已暂停。' : '分享已禁用。'
  } catch (cause) { error.value = errorText(cause, '更新分享状态失败。') }
  finally { busy.value = false }
}

async function copy(path: string) {
  if (desktop) await ensureDesktopOrigin()
  try { await navigator.clipboard.writeText(absoluteUrl(path)); message.value = '链接已复制。' }
  catch { error.value = '复制失败，请手动选中链接。' }
}

defineExpose({ show })
</script>

<template>
  <ElDialog v-model="visible" :title="`分享 · ${targetName}`" width="min(94vw, 680px)"
    :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
    <div class="file-share-dialog">
      <section>
        <h3>新建分享</h3>
        <p class="form-hint">机密关联只在私有侧栏显示。请先检查正文是否含有手写或粘贴的机密。</p>
        <form class="file-share-form" :class="{ 'is-workspace': !node }" @submit.prevent="create">
          <label>有效期<select v-model="durationHours"><option value="1">1 小时</option><option value="24">1 天</option><option value="168">7 天</option><option value="720">30 天</option><option value="">长期有效</option></select></label>
          <label>访问密码（可选）<input v-model="accessCode" type="password" minlength="6" maxlength="64" autocomplete="new-password" placeholder="至少 6 个字符" /></label>
          <label>备注标签（可选）<input v-model="label" maxlength="80" placeholder="最多 80 个字符" /></label>
          <label v-if="node" class="file-share-checkbox"><input v-model="includeSubpages" type="checkbox" :disabled="!canHaveChildNodes(node?.kind)" />包含子页面</label>
          <button class="primary-button" :disabled="busy">创建链接</button>
        </form>
      </section>
      <section>
        <h3>已有分享</h3>
        <p v-if="!links.length && !busy" class="form-hint">暂无分享链接。</p>
        <div v-for="link in links" :key="link.id" class="file-share-row">
          <input :value="absoluteUrl(link.url)" readonly aria-label="分享链接" @focus="($event.target as HTMLInputElement).select()" />
          <strong v-if="link.label" class="file-share-label">{{ link.label }}</strong>
          <small>{{ shareStatus(link, shareTime) }} · {{ link.requiresCode ? '需要密码' : '无需密码' }} · {{ !node ? '整个知识空间' : link.includeSubpages ? '包含子页面' : '仅当前页面' }} · {{ link.expiresAt ? `到期 ${new Date(link.expiresAt).toLocaleString()}` : '长期有效' }}</small>
          <div class="file-share-actions">
            <button class="text-button" :disabled="busy" @click="copy(link.url)">复制</button>
            <button v-if="!link.disabledAt" class="text-button" :disabled="busy" @click="edit(link)">编辑</button>
            <button v-if="canToggleShare(link, shareTime)" class="text-button" :disabled="busy" @click="changeState(link, link.pausedAt ? 'active' : 'paused')">{{ link.pausedAt ? '恢复' : '暂停' }}</button>
            <button v-if="!link.disabledAt" class="text-button danger" :disabled="busy" @click="changeState(link, 'disabled')">禁用</button>
          </div>
        </div>
      </section>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <p v-if="message" class="form-hint" role="status">{{ message }}</p>
    </div>
  </ElDialog>
  <ShareEditDialog :open="editingLink !== null" :link="editingLink" :workspace-name="currentWorkspaceName"
    @close="editingLink = null" @updated="onShareUpdated" />
</template>
