<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import AgentInstructionsSection from './AgentInstructionsSection.vue'
import { api, raw, ApiError, isHighRiskTag, securityCategoryLabel, securitySourceLabel, type SecurityScanInfo } from './api'
import { confirmAction } from './dialog'
import { isDesktopShell, resolveServerUrl } from './platform'
import { activeServerPublicMode, openSiteInBrowser, previewSiteRelease, releaseTag, restoreSiteRelease,
  type PublicMode, type Site, type SiteTab as Tab, type Release, type SiteCspPolicy } from './sites/siteReleases'
import UiIcon from './shared/UiIcon.vue'
import { sessionStatus } from './desktop/session'
import { errorText } from './desktop/errors'
import { fieldName, FormFieldError, moveTabFocus } from './shared/formValidation'
import { layoutState } from './mobile/layout'

withDefaults(defineProps<{ trigger?: boolean }>(), { trigger: true })
const isCompact = computed(() => layoutState.level === 'compact')
const emit = defineEmits<{ closed: [] }>()
interface SiteIndex { generationState: string; textIndexed: boolean; summary: string | null; tags: string[]; securityScan?: SecurityScanInfo }
interface PublicLink { id: string; url: string; requiresCode: boolean; createdAt: string;
  expiresAt: string | null; revokedAt: string | null; pausedAt: string | null }

const open = ref(false)
const tab = ref<Tab>('basic')
const tabBar = ref<HTMLElement>()
watch([tab, tabBar], () => {
  tabBar.value?.querySelector<HTMLElement>('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
}, { flush: 'post' })
const agentRules = ref<InstanceType<typeof AgentInstructionsSection>>()
const creating = ref(false)
const selected = ref<Site | null>(null)
const canPublish = computed(() => (selected.value?.role ?? 0) >= 2)
const canManage = computed(() => selected.value?.canManage ?? (selected.value?.role ?? 0) >= 3)
const isOwner = computed(() => selected.value?.isOwner ?? selected.value?.role === 4)

const canDelete = computed(() => selected.value?.canDelete ?? isOwner.value)
const canManageVisibility = computed(() => selected.value?.canManageVisibility ?? isOwner.value)
const canManageDomainAndCsp = computed(() => selected.value?.canManageDomainAndCsp ?? isOwner.value)
const visibleTabs = computed<readonly (readonly [Tab, string])[]>(() => {
  const items: (readonly [Tab, string])[] = [
    ['basic', '基本信息'],
    ['csp', '浏览器与外联'],
    ['agent', 'Agent 规则'],
  ]
  items.push(['releases', '发布与历史版本'], ['index', '索引'])
  if (canManage.value) items.push(['public', '公开访问'])
  return items
})


const releases = ref<Release[]>([])
const publicLinks = ref<PublicLink[]>([])
const index = ref<SiteIndex | null>(null)
const title = ref('')
const description = ref('')
const tags = ref('')
const createTitle = ref('')
const requiresCode = ref(false)
const accessCode = ref('')
const durationHours = ref('24')
const draftPublicMode = ref<PublicMode>('private')
const customSubdomainInput = ref('')
type MetadataBaseline = Readonly<Pick<Site, 'title' | 'description' | 'tags' | 'metadataVersion'>>
type CspBaseline = Readonly<SiteCspPolicy & { metadataVersion: number }>
const metadataBaseline = ref<MetadataBaseline>()
const cspBaseline = ref<CspBaseline>()
const subdomainBaseline = ref<{ value: string; metadataVersion: number }>()
const cspAllowWasm = ref(false)
const cspAllowWorkers = ref(false)
const cspAllowSelfFrames = ref(false)
const cspScriptOriginsText = ref('')
const cspConnectOriginsText = ref('')

const uploadInput = ref<HTMLInputElement | null>(null)
const busy = ref(false)
const error = ref('')
const message = ref('')

function parseTags(rawText: string): string[] {
  return rawText.split(/[,，]/).map(tag => tag.trim()).filter(Boolean)
}
function sameStringList(a: string[], b: string[]): boolean {
  return a.length === b.length && a.every((item, index) => item === b[index])
}
function metadataDraft() {
  return { title: title.value.trim(), description: description.value, tags: parseTags(tags.value) }
}

function sameMetadata(a: Omit<MetadataBaseline, 'metadataVersion'>, b: Omit<MetadataBaseline, 'metadataVersion'>) {
  return a.title === b.title && a.description === b.description && sameStringList(a.tags, b.tags)
}

function cspDraft(): SiteCspPolicy {
  return {
    allowWasm: cspAllowWasm.value,
    allowWorkers: cspAllowWorkers.value,
    allowSelfFrames: cspAllowSelfFrames.value,
    scriptOrigins: parseOriginLines(cspScriptOriginsText.value),
    connectOrigins: parseOriginLines(cspConnectOriginsText.value),
  }
}

function sameCsp(a: SiteCspPolicy, b?: SiteCspPolicy) {
  return a.allowWasm === (b?.allowWasm ?? false)
    && a.allowWorkers === (b?.allowWorkers ?? false)
    && a.allowSelfFrames === (b?.allowSelfFrames ?? false)
    && sameStringList(a.scriptOrigins, b?.scriptOrigins ?? [])
    && sameStringList(a.connectOrigins, b?.connectOrigins ?? [])
}

const metadataChanged = computed(() => !!metadataBaseline.value && !sameMetadata(metadataBaseline.value, metadataDraft()))
const cspChanged = computed(() => !!cspBaseline.value && !sameCsp(cspBaseline.value, cspDraft()))
const subdomainChanged = computed(() => customSubdomainInput.value !== subdomainBaseline.value?.value)
const metadataConflict = computed(() => {
  const baseline = metadataBaseline.value
  const site = selected.value
  return !!baseline && !!site && metadataChanged.value
    && (baseline.metadataVersion !== site.metadataVersion || !sameMetadata(baseline, site))
})
const cspConflict = computed(() => {
  const baseline = cspBaseline.value
  const site = selected.value
  return !!baseline && !!site && cspChanged.value
    && (baseline.metadataVersion !== site.metadataVersion || !sameCsp(baseline, site.cspPolicy))
})
const basicDirty = computed(() => metadataChanged.value || cspChanged.value)

function adoptMetadata(site: MetadataBaseline, keepDraft = false) {
  metadataBaseline.value = {
    title: site.title, description: site.description, tags: [...site.tags], metadataVersion: site.metadataVersion,
  }
  if (keepDraft) return
  title.value = site.title
  description.value = site.description
  tags.value = site.tags.join('，')
}

function adoptCsp(site: Pick<Site, 'cspPolicy' | 'metadataVersion'>, keepDraft = false) {
  const policy = site.cspPolicy
  const baseline = {
    metadataVersion: site.metadataVersion,
    allowWasm: policy?.allowWasm ?? false,
    allowWorkers: policy?.allowWorkers ?? false,
    allowSelfFrames: policy?.allowSelfFrames ?? false,
    scriptOrigins: [...(policy?.scriptOrigins ?? [])],
    connectOrigins: [...(policy?.connectOrigins ?? [])],
  }
  cspBaseline.value = baseline
  if (keepDraft) return
  cspAllowWasm.value = baseline.allowWasm
  cspAllowWorkers.value = baseline.allowWorkers
  cspAllowSelfFrames.value = baseline.allowSelfFrames
  cspScriptOriginsText.value = baseline.scriptOrigins.join('\n')
  cspConnectOriginsText.value = baseline.connectOrigins.join('\n')
}

function adoptSubdomain(site: Site) {
  const value = site.customSubdomain ?? ''
  subdomainBaseline.value = { value, metadataVersion: site.metadataVersion }
  customSubdomainInput.value = value
}

function discardConflictingChanges() {
  const site = selected.value
  if (!site) return
  if (metadataConflict.value) adoptMetadata(site)
  if (cspConflict.value) adoptCsp(site)
  error.value = ''
}

function keepConflictingChanges() {
  const site = selected.value
  if (!site) return
  if (metadataConflict.value) adoptMetadata(site, true)
  if (cspConflict.value) adoptCsp(site, true)
  error.value = ''
}

const siteErrorMessages: Record<string, string> = {
  subdomain_invalid_format: '子域前缀格式无效（需 3–63 位小写字母、数字或连字符，且首尾不能为连字符）。',
  subdomain_reserved: '该子域前缀为系统保留名称或无效标识，请更换其他名称。',
  subdomain_taken: '该自定义子域已被其他站点占用。',
  subdomain_in_cooldown: '该子域处于释放保护冷却期内，请更换其他名称。',
  public_access_required: '请先开启「直接公开」访问后再绑定自定义子域。',
  restricted_content: '受限站点不支持公开访问、自定义子域或扩展外联策略。',
  revision_conflict: '站点配置已被其他操作更新，请刷新后重试。',
  csp_invalid_origin: '外联源格式无效，请填写合法的 https:// 源地址（不含路径、查询串或通配符）。',
  csp_forbidden_origin: '不允许将本地地址、内网地址或平台内部域名加入外联白名单。',
  csp_too_many_origins: '单项外联源最多允许配置 20 个地址。',
}

const siteFields = {
  title: ['basic', 'site-title'],
  description: ['basic', 'site-description'],
  tags: ['basic', 'site-tags'],
  scriptorigins: ['csp', 'site-csp-scripts'],
  connectorigins: ['csp', 'site-csp-connects'],
} as const

async function showSiteFieldError(field: string) {
  const target = siteFields[fieldName(field) as keyof typeof siteFields]
  if (!target) return
  tab.value = target[0]
  await nextTick()
  document.getElementById(target[1])?.focus()
}

function fail(cause: unknown) {
  if (cause instanceof ApiError && cause.error && siteErrorMessages[cause.error]) {
    error.value = siteErrorMessages[cause.error]
    return
  }
  error.value = errorText(cause, '操作失败，请重试。')
}
const busyCountBySeq = new Map<number, number>()
let siteSeq = 0


function syncBusy(currentSeq = siteSeq) {
  busy.value = (busyCountBySeq.get(currentSeq) ?? 0) > 0
}

async function execute(
  task: () => Promise<void>,
  supersede = false,
  isCurrent?: () => boolean,
  seq = siteSeq,
) {
  if (!supersede && busy.value) return
  busyCountBySeq.set(seq, (busyCountBySeq.get(seq) ?? 0) + 1)
  syncBusy()
  error.value = ''; message.value = ''
  let invalidField: string | undefined
  try { await task() } catch (cause) { if (seq === siteSeq && (!isCurrent || isCurrent())) {
    fail(cause)
    const field = cause instanceof FormFieldError || cause instanceof ApiError ? cause.field : undefined
    invalidField = field
  } }
  finally {
    const remaining = (busyCountBySeq.get(seq) ?? 0) - 1
    if (remaining > 0) busyCountBySeq.set(seq, remaining)
    else busyCountBySeq.delete(seq)
    syncBusy()
  }
  if (invalidField && seq === siteSeq && (!isCurrent || isCurrent())) await showSiteFieldError(invalidField)
}

async function show() {
  if (agentRules.value && !(await agentRules.value.confirmLeave())) return
  siteSeq++
  syncBusy()
  accessCode.value = ''
  creating.value = true; selected.value = null; releases.value = []; publicLinks.value = []; index.value = null
  createTitle.value = ''; tab.value = 'basic'; error.value = ''; message.value = ''
  open.value = true
}

async function openFor(siteId: string, initialTab: Tab = 'basic') {
  if (agentRules.value && !(await agentRules.value.confirmLeave())) return
  const expectedSeq = ++siteSeq
  syncBusy()

  accessCode.value = ''
  creating.value = false; selected.value = null; releases.value = []; publicLinks.value = []; index.value = null
  tab.value = initialTab; open.value = true
  await execute(
    () => loadSite(siteId, expectedSeq),
    true,
    () => expectedSeq === siteSeq && !creating.value && open.value,
    expectedSeq,
  )
}
defineExpose({ openFor, show })

function changeTab(next: Tab) {
  if (next === tab.value) return
  error.value = ''; message.value = ''
  tab.value = next
}

async function closeManager(done: () => void) {
  if (agentRules.value && !(await agentRules.value.confirmLeave())) return
  siteSeq++
  syncBusy()

  done()
}

async function loadSite(siteId: string, seq: number, { localVersionBumpFrom }: { localVersionBumpFrom?: number } = {}) {
  const site = await api<Site>(`/v1/sites/${siteId}`)
  if (seq !== siteSeq || creating.value || !open.value) return
  historicalPreview.value = ''
  const previous = selected.value?.id === site.id ? selected.value : null
  const metadata = metadataBaseline.value
  const csp = cspBaseline.value
  if (previous && localVersionBumpFrom === previous.metadataVersion
    && site.metadataVersion === localVersionBumpFrom + 1
    && metadata && sameMetadata(metadata, site) && csp && sameCsp(csp, site.cspPolicy)) {
    if (metadata.metadataVersion === localVersionBumpFrom) {
      metadataBaseline.value = { ...metadata, metadataVersion: site.metadataVersion }
    }
    if (csp.metadataVersion === localVersionBumpFrom) {
      cspBaseline.value = { ...csp, metadataVersion: site.metadataVersion }
    }
  }
  if (!previous || !metadataChanged.value) adoptMetadata(site)
  if (!previous || !cspChanged.value) adoptCsp(site)
  if (!previous || !subdomainChanged.value) adoptSubdomain(site)
  if (!previous || activeServerPublicMode(previous) !== activeServerPublicMode(site)) {
    draftPublicMode.value = activeServerPublicMode(site)
  }
  selected.value = site
  if (!visibleTabs.value.some(([name]) => name === tab.value)) tab.value = 'basic'
  index.value = null; releases.value = []; publicLinks.value = []
  const isCurrentSite = () =>
    seq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  const requests: Promise<unknown>[] = [api<Release[]>(`/v1/sites/${siteId}/releases`)
    .then(value => { if (isCurrentSite()) releases.value = value })]
  if (site.currentReleaseId) requests.push(api<SiteIndex>(`/v1/sites/${siteId}/index`)
    .then(value => { if (isCurrentSite()) index.value = value }))
  requests.push(
    api<PublicLink[]>(`/v1/sites/${siteId}/public-links`)
      .then(value => { if (isCurrentSite()) publicLinks.value = value }))
  await Promise.all(requests)
}

async function create() {
  if (!createTitle.value.trim()) {
    error.value = '请输入站点标题。'
    document.getElementById('site-create-title')?.focus()
    return
  }
  const expectedSeq = siteSeq
  const isCurrentCreate = () => expectedSeq === siteSeq && open.value
  await execute(async () => {
    const site = await api<Site>('/v1/sites', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: createTitle.value.trim() }) })
    if (!isCurrentCreate()) return
    creating.value = false
    await loadSite(site.id, expectedSeq)
    if (expectedSeq !== siteSeq || creating.value || !open.value || !selected.value) return
    tab.value = 'basic'
    message.value = '站点已创建，可上传 HTML 或 ZIP 发布。'
  }, false, isCurrentCreate, expectedSeq)
}

async function saveBasicSettings() {
  const site = selected.value
  if (!site || !canManage.value || (!basicDirty.value && !agentRules.value?.isDirty) || busy.value) return
  const siteId = site.id
  const expectedSeq = siteSeq

  const shouldSaveMetadata = metadataChanged.value
  const shouldSaveCsp = cspChanged.value
  const metadataVersion = metadataBaseline.value?.metadataVersion
  let cspVersion = cspBaseline.value?.metadataVersion
  const metadata = metadataDraft()
  const draftCsp = cspDraft()
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId

  if (!isCurrent()) return
  await execute(async () => {
    if (!metadata.title) throw new FormFieldError('title', '请输入站点标题。')
    if (metadata.description.trim().length > 1000) throw new FormFieldError('description', '人工简介不能超过 1000 个字符。')
    if (metadata.tags.length > 20 || metadata.tags.some(tag => tag.length > 40)) {
      throw new FormFieldError('tags', '最多可填写 20 个标签，每个标签须为 1–40 个字符。')
    }
    if (agentRules.value && !agentRules.value.validateDraft()) {
      tab.value = 'agent'
      await nextTick()
      agentRules.value.focusEditor()
      return
    }
    try {
      if (shouldSaveMetadata) {
        const updated = await api<MetadataBaseline>(`/v1/sites/${siteId}/metadata`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json', 'If-Match': `"m${metadataVersion}"` },
          body: JSON.stringify(metadata),
        })
        if (!isCurrent() || !selected.value) return
        adoptMetadata(updated)
        if (cspBaseline.value && cspVersion === metadataVersion) {
          cspVersion = updated.metadataVersion
          cspBaseline.value = { ...cspBaseline.value, metadataVersion: cspVersion }
        }
        selected.value = { ...selected.value, ...updated }
      }
      if (shouldSaveCsp) {
        const updated = await api<Pick<Site, 'cspPolicy' | 'metadataVersion'>>(`/v1/sites/${siteId}/csp-policy`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json', 'If-Match': `"m${cspVersion}"` },
          body: JSON.stringify(draftCsp),
        })
        if (!isCurrent() || !selected.value) return
        adoptCsp(updated)
        selected.value = { ...selected.value, ...updated }
      }
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 412 && isCurrent())
        await loadSite(siteId, expectedSeq)
      throw cause
    }
    if (!isCurrent()) return
    if (agentRules.value && !await agentRules.value.saveDraft()) {
      if (isCurrent()) {
        tab.value = 'agent'
        await nextTick()
        agentRules.value.focusEditor()
      }
      return
    }
    await loadSite(siteId, expectedSeq)
    if (!isCurrent()) return
    message.value = subdomainChanged.value
      ? '站点设置已保存。（自定义子域草稿尚未单独保存）'
      : '站点设置已保存。'
  }, false, isCurrent, expectedSeq)
}

async function removeSite() {
  const site = selected.value
  if (!site || !canDelete.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const metaVersion = site.metadataVersion
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  if (!await confirmAction(
    `确定删除站点「${site.title}」吗？所有发布版本、静态文件、公开链接、访问会话都会被一并删除，且无法恢复。`,
    '删除站点', true)) return
  if (!isCurrent()) return
  await execute(async () => {
    await api<void>(`/v1/sites/${siteId}`, { method: 'DELETE',
      headers: { 'If-Match': `"m${metaVersion}"` } })
    if (!isCurrent()) return
    selected.value = null; open.value = false
  }, false, isCurrent, expectedSeq)
}

async function publish(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  const site = selected.value
  if (!file || !site || !canPublish.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const releaseId = site.currentReleaseId
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  await execute(async () => {
    const isZip = file.name.toLowerCase().endsWith('.zip')
    const isHtml = file.name.toLowerCase().endsWith('.html')
    if (!isZip && !isHtml) throw new Error('请选择 HTML 或 ZIP 文件。')
    const response = await raw(`/v1/sites/${siteId}/releases`, { method: 'POST', body: file,
      headers: { 'Content-Type': isZip ? 'application/zip' : 'text/html',
        [releaseId ? 'If-Match' : 'If-None-Match']:
          releaseId ? releaseTag(releaseId) : '*' } })
    if (!isCurrent()) return
    if (!response.ok) throw new Error(`发布失败（${response.status}）。旧版本仍可访问。`)
    await loadSite(siteId, expectedSeq)
    if (!isCurrent()) return
    message.value = '新版本已发布。'
  }, false, isCurrent, expectedSeq)
  input.value = ''
}
async function restore(release: Release) {
  const site = selected.value
  if (!site?.currentReleaseId || !canPublish.value || release.id === site.currentReleaseId) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const releaseId = site.currentReleaseId
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  if (!await confirmAction(`确定回滚到 ${new Date(release.createdAt).toLocaleString()} 的版本吗？当前版本将保留在发布记录中，访问范围不变。`, '回滚站点版本')) return
  if (!isCurrent()) return
  await execute(async () => {
    await restoreSiteRelease(siteId, releaseId, release.id)
    if (!isCurrent()) return
    await loadSite(siteId, expectedSeq)
    if (!isCurrent()) return
    message.value = '已回退到所选版本。'
  }, false, isCurrent, expectedSeq)
}

function linkStatus(link: PublicLink) {
  if (link.revokedAt) return '已撤销'
  if (link.pausedAt) return '已暂停'
  if (link.expiresAt && new Date(link.expiresAt).getTime() <= Date.now()) return '已过期'
  return selected.value?.isPublic ? '有效' : '已停用'
}
async function createLink() {
  const site = selected.value
  if (!site || !canManage.value) return
  if (requiresCode.value && accessCode.value.length < 6) { error.value = '授权码至少需要 6 个字符。'; return }
  const siteId = site.id
  const expectedSeq = siteSeq
  const existing = site.isPublic && site.publicLinksOnly
  const payload = { accessCode: requiresCode.value ? accessCode.value : null,
    durationHours: durationHours.value ? Number(durationHours.value) : null }
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  await execute(async () => {
    await api<PublicLink>(`/v1/sites/${siteId}/${existing ? 'public-links' : 'sharing'}`, {
      method: existing ? 'POST' : 'PUT', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(existing ? payload : { enabled: true, ...payload })
    })
    if (!isCurrent()) return
    accessCode.value = ''
    await loadSite(siteId, expectedSeq, existing ? undefined : { localVersionBumpFrom: site.metadataVersion })
    if (!isCurrent()) return
    message.value = '公开短链接已生成。'
  }, false, isCurrent, expectedSeq)
}
async function disablePublic() {
  const site = selected.value
  if (!site || !canManage.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  if (!await confirmAction('关闭公开访问并撤销所有公开短链接吗？已打开的公开会话也将失效。', '关闭公开访问')) return
  if (!isCurrent()) return
  await execute(async () => {
    await api<void>(`/v1/sites/${siteId}/sharing`, { method: 'PUT',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled: false }) })
    if (!isCurrent()) return
    await loadSite(siteId, expectedSeq, { localVersionBumpFrom: site.metadataVersion })
    if (!isCurrent()) return
    message.value = '公开访问已关闭。'
  }, false, isCurrent, expectedSeq)
}
async function toggleLink(link: PublicLink) {
  const siteId = selected.value?.id
  if (!siteId) return
  const expectedSeq = siteSeq
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  await execute(async () => {
    await api('/v1/sites/' + siteId + '/public-links/' + link.id + '/state', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ state: link.pausedAt ? 'active' : 'paused' })
    })
    if (!isCurrent()) return
    const next = await api<PublicLink[]>('/v1/sites/' + siteId + '/public-links')
    if (isCurrent()) publicLinks.value = next
  }, false, isCurrent, expectedSeq)
}

async function revokeLink(link: PublicLink) {
  const site = selected.value
  if (!site || !canManage.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  if (!await confirmAction('撤销这条公开短链接吗？通过它建立的访问会话将立即失效。', '撤销短链接')) return
  if (!isCurrent()) return
  await execute(async () => {
    await api<void>(`/v1/sites/${siteId}/public-links/${link.id}`, { method: 'DELETE' })
    if (!isCurrent()) return
    await loadSite(siteId, expectedSeq)
    if (!isCurrent()) return
    message.value = '短链接已撤销。'
  }, false, isCurrent, expectedSeq)
}
async function switchPublicMode(next: PublicMode) {
  const site = selected.value
  if (!site || !canManageVisibility.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const metaVersion = site.metadataVersion
  const current = activeServerPublicMode(site)
  const hasLinks = current === 'links' || publicLinks.value.some(link => !link.revokedAt)
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  if (next === 'private') {
    if (!site.isPublic) { draftPublicMode.value = 'private'; return }
    if (!await confirmAction('关闭公开访问并撤销所有公开短链接吗？已打开的公开会话也将失效。', '关闭公开访问')) return
    if (!isCurrent()) return
    await execute(async () => {
      await api<void>(`/v1/sites/${siteId}/visibility`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'If-Match': `"m${metaVersion}"` },
        body: JSON.stringify({ isPublic: false }),
      })
      if (!isCurrent()) return
      await loadSite(siteId, expectedSeq, { localVersionBumpFrom: metaVersion })
      if (!isCurrent()) return
      message.value = '已切换为私有访问。'
    }, false, isCurrent, expectedSeq)
    return
  }
  if (next === 'links') {
    if (current === 'links') { draftPublicMode.value = 'links'; return }
    if (current === 'direct') {
      if (!await confirmAction('切换为公开短链接模式后，当前匿名直达地址将停止公开访问。确定切换吗？', '切换公开模式')) return
      if (!isCurrent()) return
      await execute(async () => {
        await api<void>(`/v1/sites/${siteId}/visibility`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json', 'If-Match': `"m${metaVersion}"` },
          body: JSON.stringify({ isPublic: false }),
        })
        if (!isCurrent()) return
        await loadSite(siteId, expectedSeq, { localVersionBumpFrom: metaVersion })
        if (!isCurrent()) return
        draftPublicMode.value = 'links'
        message.value = '请生成公开短链接。'
      }, false, isCurrent, expectedSeq)
      return
    }
    draftPublicMode.value = 'links'
    return
  }
  if (current === 'direct') { draftPublicMode.value = 'direct'; return }
  if (hasLinks && !await confirmAction('开启直接公开后，所有已有公开短链接将被撤销，站点可通过固定地址直接匿名访问。确定开启吗？', '开启直接公开')) return
  if (!isCurrent()) return
  await execute(async () => {
    await api<void>(`/v1/sites/${siteId}/visibility`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json', 'If-Match': `"m${metaVersion}"` },
      body: JSON.stringify({ isPublic: true, revokePublicLinks: true }),
    })
    if (!isCurrent()) return
    await loadSite(siteId, expectedSeq, { localVersionBumpFrom: metaVersion })
    if (!isCurrent()) return
    message.value = '已开启直接公开访问。'
  }, false, isCurrent, expectedSeq)
}
async function saveCustomSubdomain(subdomain: string | null = customSubdomainInput.value.trim() || null) {
  const site = selected.value
  if (!site || !canManageDomainAndCsp.value) return
  const siteId = site.id
  const expectedSeq = siteSeq
  const baseline = subdomainBaseline.value
  const metaVersion = baseline && baseline.value !== (site.customSubdomain ?? '')
    ? baseline.metadataVersion : site.metadataVersion
  const isCurrent = () => expectedSeq === siteSeq && !creating.value && open.value && selected.value?.id === siteId
  await execute(async () => {
    await api(`/v1/sites/${siteId}/custom-subdomain`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json', 'If-Match': `"m${metaVersion}"` },
      body: JSON.stringify({ subdomain }),
    })
    if (!isCurrent()) return
    customSubdomainInput.value = baseline?.value ?? ''
    await loadSite(siteId, expectedSeq, { localVersionBumpFrom: site.metadataVersion })
    if (!isCurrent()) return
    message.value = subdomain ? '自定义子域已保存。' : '自定义子域已清除。'
  }, false, isCurrent, expectedSeq)
}
function parseOriginLines(rawText: string): string[] {
  return rawText.split(/[\r\n,，]+/).map(item => item.trim()).filter(Boolean)
}
const desktopShell = isDesktopShell()
const desktopServerOrigin = ref('')
async function ensureDesktopOrigin() {
  if (!desktopShell || desktopServerOrigin.value) return desktopServerOrigin.value
  try {
    desktopServerOrigin.value = (await sessionStatus()).server || ''
  } catch { /* ignore when session status is unavailable */ }
  return desktopServerOrigin.value
}
onMounted(() => { void ensureDesktopOrigin() })
function absoluteUrl(url: string) { return resolveServerUrl(url, desktopShell ? desktopServerOrigin.value : null) }

async function copyLink(url: string, successText = '短链接已复制。') {
  if (desktopShell) await ensureDesktopOrigin()
  try { await navigator.clipboard.writeText(absoluteUrl(url)); message.value = successText }
  catch { error.value = '无法复制，请手动选择链接。' }
}
const historicalPreview = ref('')
async function previewRelease(release: Release) {
  const site = selected.value
  const seq = siteSeq
  if (!site || desktopShell) return
  historicalPreview.value = ''
  await execute(async () => {
    const url = await previewSiteRelease(site.id, release.id, true)
    if (seq === siteSeq && open.value) historicalPreview.value = url
  })
}
async function visit() {
  const site = selected.value
  const seq = siteSeq
  if (!site?.currentReleaseId) return
  await execute(() => openSiteInBrowser(site.id, () => seq === siteSeq && open.value))
}
</script>

<template>
  <button v-if="trigger" class="secondary-button" @click="show">站点</button>
  <ElDialog v-model="open" class="site-manager-dialog" :title="creating ? '新建站点' : selected ? `管理站点 · ${selected.title}` : '管理站点'"
    :width="creating ? 'min(92vw, 460px)' : 'min(calc(100vw - 32px), 900px)'"
    append-to-body
    :align-center="!isCompact"
    :fullscreen="isCompact"
    :class="{ 'mobile-fullscreen-dialog': isCompact, 'app-fixed-dialog': !isCompact && !creating }"
    :before-close="closeManager" destroy-on-close @closed="emit('closed')">
    <div v-if="creating" class="workspace-settings site-settings-create">
      <form id="site-create" @submit.prevent="create">
        <label for="site-create-title">站点名称</label>
        <input id="site-create-title" v-model="createTitle" aria-label="新站点标题" placeholder="输入站点名称" maxlength="200" required />
        <p class="form-hint">新站点默认为私有。创建后可上传 HTML 或 ZIP 发布。</p>
      </form>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <p v-if="message" class="form-hint" role="status">{{ message }}</p>
    </div>
    <div v-else-if="selected" class="workspace-settings site-settings dialog-shell-layout">
      <div ref="tabBar" class="site-dialog-tabs" role="tablist" aria-label="站点管理"
        @keydown="moveTabFocus($event, visibleTabs.map(item => item[0]), tab, next => { void changeTab(next) })">
        <button v-for="item in visibleTabs" :key="item[0]" type="button"
          role="tab" :tabindex="tab === item[0] ? 0 : -1"
          :aria-selected="tab === item[0]" :class="{ active: tab === item[0] }"
          @click="changeTab(item[0])">{{ item[1] }}</button>
      </div>
      <div v-show="tab === 'agent'" class="dialog-tab-fill">
        <AgentInstructionsSection :key="selected.id" ref="agentRules" kind="site"
          :resource-id="selected.id" :read-only="!canManage" :fill-height="!isCompact" />
      </div>
      <div v-show="tab !== 'agent'" class="dialog-tab-scroll">
        <div v-if="tab === 'basic'" class="site-tab-content">
          <div class="site-basic-form">
            <section class="site-card">
              <h3>基本信息</h3>
              <label for="site-title">标题</label><input id="site-title" v-model="title" maxlength="200" required :disabled="busy || !canManage" />
              <label for="site-description">人工简介</label><textarea id="site-description" v-model="description" rows="3" maxlength="1000" :disabled="busy || !canManage" />
              <label for="site-tags">人工标签</label><input id="site-tags" v-model="tags" placeholder="用逗号分隔" :disabled="busy || !canManage" />
            </section>
          </div>
        </div>
        <div v-else-if="tab === 'csp'" class="site-tab-content">
            <section class="site-card">
              <h3>浏览器与外联能力（CSP）</h3>
              <div class="site-checkbox-grid">
                <label><input type="checkbox" v-model="cspAllowWasm" :disabled="busy || !canManageDomainAndCsp" /> 允许 WebAssembly (WASM)</label>
                <label><input type="checkbox" v-model="cspAllowWorkers" :disabled="busy || !canManageDomainAndCsp" /> 允许 Web Worker</label>
                <label><input type="checkbox" v-model="cspAllowSelfFrames" :disabled="busy || !canManageDomainAndCsp" /> 允许同源内嵌框</label>
              </div>
              <label for="site-csp-scripts">外联脚本源（script-src）</label>
              <textarea id="site-csp-scripts" v-model="cspScriptOriginsText" rows="2" :disabled="busy || !canManageDomainAndCsp" placeholder="每行一个 https:// 源，例如 https://cdn.jsdelivr.net" />
              <label for="site-csp-connects">外联请求源（connect-src）</label>
              <textarea id="site-csp-connects" v-model="cspConnectOriginsText" rows="2" :disabled="busy || !canManageDomainAndCsp" placeholder="每行一个 https:// 源，例如 https://huggingface.co" />
            </section>
        </div>
        <div v-else-if="tab === 'releases'" class="site-tab-content">
          <section class="site-card">
            <p class="form-hint">机密关联只在私有侧栏显示。发布前请检查上传文件中的明文。</p>
            <div class="site-card-heading"><h3>发布与历史版本</h3><button v-if="selected.currentReleaseId" class="text-button" :disabled="busy" @click="visit">打开站点 ↗</button></div>
            <div class="site-publish-actions">
              <button v-if="canPublish" type="button" class="primary-button" :disabled="busy" @click="uploadInput?.click()">
                <UiIcon name="upload" :size="16" />上传并发布 HTML / ZIP
              </button>
              <input ref="uploadInput" type="file" accept=".html,.zip,text/html,application/zip" hidden @change="publish" />
            </div>
            <p v-if="!releases.length" class="form-hint">{{ busy ? '正在读取发布记录…' : '尚无发布版本。' }}</p>
            <div v-for="(release, i) in releases" :key="release.id" class="permission-row">
              <button v-if="!desktopShell" type="button" class="text-button" :disabled="busy" @click="previewRelease(release)">预览此版本</button>
              <span>v{{ releases.length - i }}　{{ new Date(release.createdAt).toLocaleString() }} · {{ release.fileCount }} 个文件 <strong v-if="release.id === selected.currentReleaseId">当前版本</strong></span>
              <button v-if="canPublish && release.id !== selected.currentReleaseId" class="text-button" :disabled="busy" @click="restore(release)">回滚到此版本</button>
            </div>
            <p v-if="desktopShell && releases.length" class="form-hint">桌面端不支持内嵌预览历史站点版本，请在浏览器中打开管理页查看。</p>
          </section>
          <iframe v-if="!desktopShell && historicalPreview" :src="historicalPreview" title="历史版本预览"
            sandbox="allow-scripts" referrerpolicy="no-referrer" style="width: 100%; min-height: 20rem; border: 0" />
          <section v-if="canDelete" class="site-card">
            <h3>删除站点</h3>
            <p class="form-hint">删除会同时移除所有发布版本、静态文件、公开链接、访问会话，且无法恢复。</p>
            <div class="dialog-actions"><button type="button" class="text-button danger" :disabled="busy" @click="removeSite">删除站点</button></div>
          </section>
        </div>
        <div v-else-if="tab === 'index'" class="site-tab-content">
          <section class="site-card">
            <div class="site-card-heading"><h3>自动索引</h3></div>
            <p v-if="!selected.currentReleaseId" class="form-hint">发布站点后可查看索引信息。</p>
            <template v-else-if="index">
              <p class="form-hint">{{ index.textIndexed ? '正文已索引' : '正文等待索引' }} · {{ index.generationState === 'complete' ? '摘要已生成' : index.generationState === 'retrying' ? '生成失败，正在重试' : '等待摘要生成' }} <span v-if="index.securityScan?.riskLevel === 'high'" class="security-risk-badge high">高危内容</span></p>
              <div v-if="index.securityScan?.riskLevel === 'high'" class="security-scan-alert">
                <p><strong>高危风险类型：</strong>{{ index.securityScan.categories.map(securityCategoryLabel).join('、') }}</p>
                <ul v-if="index.securityScan.findings.length" class="security-finding-list">
                  <li v-for="(finding, idx) in index.securityScan.findings" :key="idx">
                    <div class="security-finding-head">
                      <span class="security-finding-cat">{{ securityCategoryLabel(finding.category) }}</span>
                      <span class="security-finding-src">{{ securitySourceLabel(finding.source) }}</span>
                      <span>{{ finding.reason }}</span>
                    </div>
                    <code v-if="finding.evidence" class="security-finding-evidence">{{ finding.evidence }}</code>
                  </li>
                </ul>
              </div>
              <p v-if="index.summary">{{ index.summary }}</p>
              <div v-if="index.tags.length" class="index-tag-list">
                <span v-for="tag in index.tags" :key="tag" class="index-tag" :class="{ 'high-risk': isHighRiskTag(tag) }">{{ tag }}</span>
              </div>
            </template>
          </section>
        </div>
        <div v-else-if="tab === 'public' && canManage" class="site-tab-content">
            <section v-if="canManageVisibility" class="site-card">
              <div class="site-card-heading">
                <h3>公开访问模式</h3>
                <button v-if="selected.isPublic" type="button" class="text-button danger" :disabled="busy" @click="disablePublic">关闭公开访问</button>
              </div>
              <p class="form-hint">切换为私有或直接公开后立即生效。已生效的更改不会随弹窗取消。</p>
              <div class="site-mode-group" role="radiogroup" aria-label="公开访问模式">
                <button type="button" role="radio" :aria-checked="draftPublicMode === 'private'" :class="{ active: draftPublicMode === 'private' }" :disabled="busy" @click="switchPublicMode('private')">私有</button>
                <button type="button" role="radio" :aria-checked="draftPublicMode === 'links'" :class="{ active: draftPublicMode === 'links' }" :disabled="busy" @click="switchPublicMode('links')">公开短链接</button>
                <button type="button" role="radio" :aria-checked="draftPublicMode === 'direct'" :class="{ active: draftPublicMode === 'direct' }" :disabled="busy" @click="switchPublicMode('direct')">直接公开</button>
              </div>
            </section>
            <section v-else-if="selected.isPublic && !selected.publicLinksOnly" class="site-card">
              <h3>公开访问模式</h3>
              <p class="form-hint">当前站点已设为直接公开，仅您可切换直接公开或修改自定义子域。</p>
            </section>
            <section v-if="canManageDomainAndCsp && (draftPublicMode === 'direct' || selected.customSubdomain || subdomainChanged)" class="site-card">
              <div class="site-card-heading">
                <h3>访问地址与自定义子域</h3>
                <span v-if="selected.customSubdomain && !selected.customSubdomainActive" class="site-status-badge">已暂停（开启直接公开后恢复生效）</span>
              </div>
              <div v-if="selected.siteUrl || selected.defaultSiteUrl" class="site-inline-url">
                <input :value="absoluteUrl(selected.siteUrl || selected.defaultSiteUrl || '')" readonly aria-label="站点访问地址" @focus="($event.target as HTMLInputElement).select()" />
                <button type="button" class="text-button" :disabled="busy" @click="copyLink((selected.siteUrl || selected.defaultSiteUrl)!, '访问地址已复制。')">复制</button>
              </div>
              <form v-if="selected.wildcardEnabled" class="site-subdomain-form" @submit.prevent="saveCustomSubdomain()">
                <div class="site-subdomain-field">
                  <input v-model="customSubdomainInput" aria-label="自定义子域前缀" placeholder="例如 trails" maxlength="63" :disabled="busy || activeServerPublicMode(selected) !== 'direct'" />
                  <span class="site-subdomain-suffix">{{ selected.wildcardDomainSuffix }}</span>
                </div>
                <button type="submit" class="primary-button" :disabled="busy || activeServerPublicMode(selected) !== 'direct'">保存子域</button>
                <button v-if="selected.customSubdomain" type="button" class="text-button danger" :disabled="busy" @click="saveCustomSubdomain(null)">清除子域</button>
                <button v-if="subdomainChanged" type="button" class="text-button" :disabled="busy"
                  @click="adoptSubdomain(selected)">取消子域编辑</button>
              </form>
            </section>
            <section v-if="canManageVisibility ? (draftPublicMode === 'links' || publicLinks.length) : !(selected.isPublic && !selected.publicLinksOnly)" class="site-card">
              <div class="site-card-heading">
                <h3>公开短链接</h3>
                <button v-if="!canManageVisibility && selected.isPublic && selected.publicLinksOnly" type="button" class="text-button danger" :disabled="busy" @click="disablePublic">关闭公开访问</button>
              </div>
              <p class="form-hint">每条短链接可单独设置授权码和有效期；撤销后通过该链接建立的访问会话立即失效。</p>
              <form class="site-link-form" @submit.prevent="createLink">
                <label>访问方式<select v-model="requiresCode"><option :value="false">持有链接即可访问</option><option :value="true">需要授权码</option></select></label>
                <label v-if="requiresCode">授权码<input v-model="accessCode" minlength="6" maxlength="64" required autocomplete="off" placeholder="至少 6 个字符" /></label>
                <label>公开时长<select v-model="durationHours"><option value="1">1 小时</option><option value="24">1 天</option><option value="168">7 天</option><option value="720">30 天</option><option value="">长期有效</option></select></label>
                <button class="primary-button" :disabled="busy">{{ selected.isPublic && selected.publicLinksOnly ? '新增短链接' : '启用公开并生成链接' }}</button>
              </form>
              <div v-if="publicLinks.length" class="site-link-list" aria-label="公开短链接">
                <div v-for="link in publicLinks" :key="link.id" class="site-link-row">
                  <div><input :value="absoluteUrl(link.url)" readonly aria-label="公开短链接" @focus="($event.target as HTMLInputElement).select()" />
                    <small>{{ link.requiresCode ? '需授权码' : '无需授权码' }} · {{ link.expiresAt ? `到期 ${new Date(link.expiresAt).toLocaleString()}` : '长期有效' }} · {{ linkStatus(link) }}</small></div>
                  <button class="text-button" :disabled="busy" @click="copyLink(link.url)">复制</button>
                  <button v-if="!link.revokedAt && (!link.expiresAt || Date.parse(link.expiresAt) > Date.now())"
                    class="text-button" :disabled="busy" @click="toggleLink(link)">{{ link.pausedAt ? '恢复' : '暂停' }}</button>
                  <button v-if="!link.revokedAt" class="text-button danger" :disabled="busy" @click="revokeLink(link)">撤销</button>
                </div>
              </div>
              <p v-else class="form-hint">暂无公开短链接。</p>
            </section>
        </div>
      </div>
      <div v-if="metadataConflict || cspConflict" class="dialog-shell-feedback" role="alert">
        <p class="form-error">其他操作已更新站点配置。请查看服务器配置，再选择如何处理草稿。</p>
        <details class="site-conflict-values">
          <summary>查看服务器配置（版本 {{ selected.metadataVersion }}）</summary>
          <dl v-if="metadataConflict">
            <dt>站点标题</dt><dd>{{ selected.title }}</dd>
            <dt>人工简介</dt><dd>{{ selected.description || '无' }}</dd>
            <dt>标签</dt><dd>{{ selected.tags.join('，') || '无' }}</dd>
          </dl>
          <dl v-if="cspConflict">
            <dt>允许 WebAssembly</dt><dd>{{ selected.cspPolicy?.allowWasm ? '是' : '否' }}</dd>
            <dt>允许 Web Worker</dt><dd>{{ selected.cspPolicy?.allowWorkers ? '是' : '否' }}</dd>
            <dt>允许同源子框架</dt><dd>{{ selected.cspPolicy?.allowSelfFrames ? '是' : '否' }}</dd>
            <dt>脚本来源</dt><dd>{{ selected.cspPolicy?.scriptOrigins.join('，') || '无' }}</dd>
            <dt>外联来源</dt><dd>{{ selected.cspPolicy?.connectOrigins.join('，') || '无' }}</dd>
          </dl>
        </details>
        <p class="form-hint">选择保留后，再点保存会用本地草稿替换冲突的服务器配置。</p>
        <button type="button" class="secondary-button" :disabled="busy"
          @click="discardConflictingChanges">放弃冲突草稿并载入服务器配置</button>
        <button type="button" class="secondary-button" :disabled="busy"
          @click="keepConflictingChanges">保留本地草稿并基于最新版本继续保存</button>
      </div>
      <div v-if="error || message" class="dialog-shell-feedback">
        <p v-if="error" class="form-error" role="alert">{{ error }}</p>
        <p v-if="message" class="form-hint" role="status">{{ message }}</p>
      </div>
    </div>
    <div v-else class="dialog-tab-scroll">
      <p v-if="busy" class="form-hint">正在加载站点…</p>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <p v-if="message" class="form-hint" role="status">{{ message }}</p>
    </div>
    <template v-if="creating || selected" #footer>
      <button type="button" class="secondary-button" :disabled="busy" @click="closeManager(() => { open = false })">取消</button>
      <button v-if="creating" type="submit" form="site-create" class="primary-button" :disabled="busy">保存</button>
      <button v-else type="button" class="primary-button" :disabled="busy || (!basicDirty && !agentRules?.isDirty)" @click="saveBasicSettings">保存</button>
    </template>
  </ElDialog>
</template>

<style scoped>
.site-settings-create, .site-settings { --control-border: #758781; }
.site-settings input:not([type="checkbox"]), .site-settings textarea { width: 100%; }
.site-dialog-tabs button { font-size: 13px; min-height: 44px; color: #55626b; }
.site-dialog-tabs button.active { color: var(--accent); }
.site-dialog-tabs button:focus-visible { outline-offset: -2px; }
.site-tab-content { padding-top: 0; gap: 20px; }
.site-card { padding: 0; border: none; }
.site-card + .site-card { padding-top: 20px; border-top: 1px solid var(--line); }
.site-card h3 { font-size: 15px; color: var(--ink); }
.site-card .site-card-heading h3 { margin: 0; }
.site-card-heading { margin-bottom: 12px; flex-wrap: wrap; }
.site-basic-form label { margin: 14px 0 6px; }
.site-publish-actions { margin-bottom: 16px; }
.site-publish-actions button { display: inline-flex; align-items: center; gap: 6px; }
.site-settings .permission-row { flex-wrap: wrap; }
.site-settings .permission-row strong { white-space: nowrap; }
.site-settings .permission-row > span { flex: 1; overflow-wrap: anywhere; }
.site-settings .dialog-shell-feedback { overflow-wrap: anywhere; }
:global(.site-manager-dialog .el-dialog__footer) { display: flex; justify-content: flex-end; gap: 8px; }
:global(.site-manager-dialog .el-dialog__title) { display: block; text-overflow: ellipsis; white-space: nowrap; overflow: hidden; }
[data-layout="compact"] .site-settings :is(button, .site-checkbox-grid label) { min-height: 44px; font-size: 14px; }
[data-layout="compact"] .site-settings button.primary-button { min-height: 48px; }
[data-layout="compact"] .site-settings .permission-row > span { order: -1; flex: 0 0 100%; }
[data-layout="compact"] .site-checkbox-grid { gap: 0 12px; }
[data-layout="compact"] .site-tab-content { padding-top: 16px; }
[data-layout="compact"] .site-settings .form-hint { font-size: 14px; }

.site-conflict-values {
  max-height: 12rem;
  overflow: auto;
  overflow-wrap: anywhere;
}
.site-conflict-values dd { white-space: pre-wrap; }
</style>
