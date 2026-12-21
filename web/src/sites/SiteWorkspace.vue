<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { api } from '../api'
import { errorText } from '../desktop/errors'
import { confirmAction } from '../dialog'
import { layoutState } from '../mobile/layout'
import { isDesktopShell } from '../platform'
import UiIcon from '../shared/UiIcon.vue'
import SiteVisibility from './SiteVisibility.vue'
import { useProjectTreeReader } from '../tasks/projectTreeReader'
import type { ProjectNode } from '../tasks/projectUi'
import { AbortableGeneration } from '../workbench/requestGuards'
import { openSiteInBrowser, previewSiteRelease, restoreSiteRelease, siteAccess,
  type Release, type Site, type SiteTab } from './siteReleases'

const props = defineProps<{
  site: Site
  pagePath: string
  reloading: boolean
  refreshVersion?: number
  reloadSites?: () => Promise<void>
}>()
const emit = defineEmits<{
  create: []
  manage: [tab: SiteTab]
  project: [id: string]
  reload: []
}>()
const desktop = isDesktopShell()
const canManage = computed(() => props.site.canManage ?? props.site.role >= 3)
const canPublish = computed(() => props.site.role >= 2)
const access = computed(() => siteAccess(props.site))
const work = ref<HTMLElement>()
const menu = ref<HTMLDetailsElement>()
const loading = ref(false)
const restoring = ref(false)
const error = ref('')
const restored = ref<{ id: string; version: string }>()
const releaseError = ref('')
const previewError = ref('')
const previewUrl = ref('')
const releases = ref<Release[]>([])
const selectedId = ref('')
const publishedId = computed(() => props.site.currentReleaseId)
const previewId = computed(() => selectedId.value || publishedId.value)
const historical = computed(() => previewId.value !== publishedId.value)
const projectReader = useProjectTreeReader()
const projects = ref<ProjectNode[]>([])
const projectError = ref(false)
const previewRequest = new AbortableGeneration()
const releaseRequest = new AbortableGeneration()
const lifetime = new AbortController()
onBeforeUnmount(() => {
  lifetime.abort()
  previewRequest.cancel()
  releaseRequest.cancel()
})

// Releases are returned newest first. The API has no editable names or source filenames.
const dates = new Intl.DateTimeFormat('zh-CN', { year: 'numeric', month: 'long', day: 'numeric' })
const times = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false })
const records = computed(() => releases.value.map((release, index) => ({
  ...release, version: 'v' + (releases.value.length - index),
  date: dates.format(new Date(release.createdAt)), time: times.format(new Date(release.createdAt)),
})))
const published = computed(() => records.value.find(record => record.id === publishedId.value))
const preview = computed(() => records.value.find(record => record.id === previewId.value))

async function loadRecords() {
  const { generation, signal } = releaseRequest.begin()
  releaseError.value = ''
  loading.value = !!publishedId.value
  if (!publishedId.value) { releases.value = []; return }
  try {
    const items = await api<Release[]>(`/v1/sites/${props.site.id}/releases`, { signal })
    if (!releaseRequest.isCurrent(generation)) return
    releases.value = items
    if (!published.value) releaseError.value = '未找到当前发布版本，请刷新发布记录。'
  } catch (cause) {
    if (releaseRequest.isCurrent(generation)) {
      releases.value = []
      releaseError.value = errorText(cause)
    }
  } finally {
    if (releaseRequest.isCurrent(generation)) loading.value = false
  }
}

async function loadProjects() {
  projectError.value = false
  try {
    const getTree = await projectReader.read()
    if (lifetime.signal.aborted) return
    projects.value = getTree().nodes.filter(project => !project.isNameOnly &&
      project.effectiveSites.some(site => site.accessible && site.id === props.site.id))
  } catch {
    if (!lifetime.signal.aborted) projectError.value = true
  }
}

async function refreshPreview() {
  const { generation, signal } = previewRequest.begin()
  const id = previewId.value
  previewError.value = ''
  previewUrl.value = ''
  if (!id || desktop) return
  try {
    const path = historical.value ? '' : props.pagePath
    const url = await previewSiteRelease(props.site.id, id, historical.value, path, signal)
    if (previewRequest.isCurrent(generation)) previewUrl.value = url
  } catch (cause) {
    if (previewRequest.isCurrent(generation)) previewError.value = errorText(cause)
  }
}

function chooseRelease(id: string, event?: MouseEvent) {
  if (restoring.value) return
  error.value = ''
  restored.value = undefined
  selectedId.value = id === publishedId.value ? '' : id
  if (event?.detail !== 0 && layoutState.level !== 'wide' && work.value) work.value.scrollTop = 0
}

function showCurrent() {
  if (historical.value && publishedId.value) chooseRelease(publishedId.value)
  else void refreshPreview()
}

async function rollback() {
  const from = published.value
  const target = preview.value
  if (restoring.value || props.reloading || !canPublish.value || !from || !target || !historical.value) return
  restoring.value = true
  const isCurrent = () => !lifetime.signal.aborted && publishedId.value === from.id && previewId.value === target.id
  try {
    const accepted = await confirmAction(
      `「${props.site.title}」将切换到 ${target.version}（${target.date} ${target.time}）。当前发布 ${from.version} 将保留在发布记录中，访问范围不变。`,
      `回滚到 ${target.version}`, false, '确认回滚', lifetime.signal)
    if (!accepted || !isCurrent() || !canPublish.value) return
    error.value = ''
    await restoreSiteRelease(props.site.id, from.id, target.id)
    if (!isCurrent()) return
    restored.value = target
    emit('reload')
  } catch (cause) {
    if (isCurrent()) error.value = errorText(cause)
  } finally {
    restoring.value = false
  }
}

async function openPreview(currentOnly = false) {
  const id = previewId.value
  if (!id) return
  const historicalPage = !currentOnly && historical.value
  const subpage = !currentOnly && !historicalPage && !desktop && props.pagePath
  const isCurrent = () => !lifetime.signal.aborted && id === previewId.value
  error.value = ''
  // Desktop preview cookies cannot be shared with the system browser. Open its paired workbench for history.
  const getUrl = historicalPage && desktop
    ? async () => `/sites/${props.site.id}`
    : historicalPage || subpage
      ? () => previewSiteRelease(props.site.id, id, historicalPage, subpage || '', lifetime.signal)
      : undefined
  try { await openSiteInBrowser(props.site.id, isCurrent, getUrl) }
  catch (cause) { if (isCurrent()) error.value = errorText(cause) }
}

async function retry() {
  error.value = ''
  if (props.reloadSites) await props.reloadSites()
  else emit('reload')
  void loadRecords()
  void refreshPreview()
}

function closeMenu(restoreFocus = false) {
  if (!menu.value) return
  menu.value.open = false
  if (restoreFocus) menu.value.querySelector('summary')?.focus()
}

function leaveMenu(event: FocusEvent) {
  if (!menu.value?.contains(event.relatedTarget as Node | null)) closeMenu()
}

watch(publishedId, () => {
  selectedId.value = ''
  void loadRecords()
}, { immediate: true })
watch(() => props.refreshVersion, () => {
  void loadRecords()
})
watch(() => props.pagePath, () => { selectedId.value = '' })
watch([previewId, publishedId, () => props.pagePath], refreshPreview, { immediate: true })
void loadProjects()

defineExpose({ showCurrent, refreshPreview, retry, openCurrent: () => openPreview(true) })
</script>

<template>
  <header v-if="layoutState.level !== 'compact'" class="site-title-bar">
    <h1 :title="site.title">{{ site.title }}</h1>
    <SiteVisibility :site="site" @click="emit('manage', canManage ? 'public' : 'basic')" />
    <div class="site-actions">
      <button class="secondary-button" type="button" @click="emit('manage', 'basic')">
        <UiIcon name="settings" :size="16" />管理站点
      </button>
      <button v-if="canPublish && publishedId" class="primary-button" type="button" @click="emit('manage', 'releases')">
        <UiIcon name="upload" :size="16" />上传与发布
      </button>
      <details ref="menu" @focusout="leaveMenu" @keydown.esc.prevent="closeMenu(true)">
        <summary aria-label="站点操作" title="站点操作"><UiIcon name="dots" /></summary>
        <div class="site-actions-list" @click="closeMenu(true)">
          <button v-if="publishedId" type="button" @click="openPreview(true)"><UiIcon name="open" />打开当前发布</button>
          <button v-if="publishedId" type="button" @click="retry"><UiIcon name="reload" />刷新发布记录</button>
          <button type="button" @click="emit('manage', 'agent')"><UiIcon name="rules" />Agent 规则</button>
          <button type="button" @click="emit('create')"><UiIcon name="add" />新建站点</button>
        </div>
      </details>
    </div>
  </header>
  <p v-if="restored && restored.id === publishedId" class="result" role="status">已回滚到 {{ restored.version }}，访问范围不变。</p>
  <div v-if="error" class="form-error" role="alert">
    {{ error }} <button class="text-button" type="button" @click="retry">刷新发布记录</button>
  </div>
  <div ref="work" class="site-work">
    <section v-if="publishedId" class="site-preview" aria-label="版本预览">
      <div class="preview-label">
        <span aria-live="polite">{{ historical ? '历史版本预览' : '站点预览' }}　{{ preview?.version }}</span>
        <button type="button" class="text-button" @click="openPreview()">
          <UiIcon name="open" :size="15" />{{ historical && desktop ? '打开网页版' : '独立预览' }}
        </button>
      </div>
      <div v-if="desktop" class="preview-fallback">
        <UiIcon name="open" :size="30" />
        <p v-if="historical">请在已配对的网页端选择 {{ preview?.version }} 查看历史版本。</p>
        <p v-else>点击「独立预览」，在系统浏览器中打开当前发布版本。</p>
      </div>
      <div v-else-if="previewError" class="preview-fallback" role="alert">
        <p>{{ previewError }}</p>
        <button type="button" class="secondary-button" @click="retry">刷新后重试</button>
      </div>
      <iframe v-else-if="previewUrl" :key="previewUrl" :src="previewUrl" referrerpolicy="no-referrer"
        :title="site.title + (historical ? ' 历史版本预览' : ' 站点预览')"
        :sandbox="historical ? 'allow-scripts' : 'allow-scripts allow-popups allow-popups-to-escape-sandbox'" />
      <div v-else class="preview-fallback" role="status">正在载入站点预览…</div>
    </section>
    <div v-else class="preview-fallback unpublished">
      <UiIcon name="sites" :size="32" />
      <h2>尚未发布</h2>
      <p>上传 HTML 或 ZIP 后，这里会显示站点预览。</p>
      <button v-if="canPublish" class="primary-button" type="button" @click="emit('manage', 'releases')">
        <UiIcon name="upload" :size="16" />上传与发布
      </button>
    </div>
    <aside class="versions" aria-label="发布与访问">
      <div v-if="publishedId" class="release-history">
        <div class="section-title">
          <h2>发布记录</h2>
          <small v-if="loading">加载中…</small>
          <small v-else-if="!releaseError">{{ records.length }} 个版本</small>
        </div>
        <p v-if="releaseError" class="form-error" role="alert">
          {{ releaseError }} <button type="button" class="text-button" @click="retry">重试</button>
        </p>
        <div class="releases">
          <button v-for="release in records" :key="release.id" class="version-entry" type="button"
            :aria-pressed="release.id === previewId" :disabled="restoring" @click="chooseRelease(release.id, $event)">
            <span class="version-heading">
              <strong>{{ release.version }}　{{ release.date }}</strong>
              <span v-if="release.id === publishedId" class="version-tag">当前发布</span>
            </span>
            <small><time :datetime="release.createdAt">{{ release.time }}</time>　·　{{ release.fileCount }} 个文件</small>
          </button>
        </div>
        <div v-if="historical && published && preview" class="past-actions">
          <button class="secondary-button" type="button" :disabled="restoring" @click="showCurrent">返回当前</button>
          <button v-if="canPublish" class="secondary-button" type="button" :disabled="restoring || reloading" @click="rollback">
            <UiIcon name="history" :size="16" />回滚到 {{ preview.version }}
          </button>
        </div>
      </div>
      <section class="site-meta">
        <h2>访问与关联</h2>
        <button type="button" class="access-row" @click="emit('manage', canManage ? 'public' : 'basic')">
          <UiIcon :name="access.icon" :size="16" /><span>{{ access.label }}</span><UiIcon name="right" :size="15" />
        </button>
        <button v-for="project in projects" :key="project.id" type="button" class="access-row"
          :title="'打开项目 · ' + project.name" @click="emit('project', project.id)">
          <UiIcon name="tasks" :size="16" /><span>{{ project.name }}</span><UiIcon name="right" :size="15" />
        </button>
        <button v-if="projectError" class="text-button" type="button" @click="loadProjects">重新加载关联项目</button>
        <small>{{ access.help }}</small>
      </section>
    </aside>
  </div>
</template>

<style scoped>
.site-title-bar, .site-actions, .site-actions-list button, .site-title-bar summary,
.primary-button, .secondary-button, .text-button, .preview-label, .section-title,
.version-heading, .past-actions, .access-row {
  display: flex;
  align-items: center;
  gap: 8px;
}
.site-title-bar, .site-work { --gutter: clamp(20px, 2.3vw, 32px); --quiet: #55626b; }
.site-title-bar {
  min-height: 60px;
  padding: 8px var(--gutter);
  border-bottom: 1px solid var(--line);
}
h1, h2 { margin: 0; font-size: 15px; line-height: 20px; font-weight: 650; }
h1, .access-row span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
svg { flex: none; }
.site-title-bar button, .site-title-bar summary, .version-entry, .access-row {
  border-radius: var(--control-radius);
}
.site-title-bar summary, .site-actions-list button, .access-row, .version-entry {
  border: 0;
  background: transparent;
  color: var(--ink-2);
}
.site-actions { flex: none; margin-left: auto; gap: 6px; }
.site-actions details { position: relative; }
.site-actions summary { justify-content: center; list-style: none; cursor: pointer; width: 32px; height: 32px; }
.site-actions summary::-webkit-details-marker { display: none; }
.site-actions-list {
  position: absolute;
  right: 0;
  z-index: 4;
  background: var(--surface);
  width: 168px;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: 8px;
  box-shadow: var(--refined-shadow-pop);
}
.site-actions-list button { width: 100%; min-height: 34px; padding: 0 8px; }
.site-actions-list button:hover, .site-actions summary:hover, .access-row:hover, .version-entry:hover { background: var(--canvas); }
.secondary-button, .primary-button, .text-button { gap: 6px; justify-content: center; min-height: 34px; font-size: 13px; }
.secondary-button, .text-button { font-weight: 500; }
.text-button { min-height: 28px; padding: 0 8px; font-size: 12px; }
.result, .form-error { display: flex; flex-wrap: wrap; align-items: center; margin: 0; padding: 8px 20px; overflow-wrap: anywhere; }
.result { background: var(--accent-soft); color: var(--accent); }
.site-work {
  display: grid;
  grid-template-columns: minmax(0, 1fr) clamp(284px, 24vw, 390px);
  grid-template-rows: minmax(0, 1fr);
  flex: 1;
  min-height: 0;
  overflow: auto;
}
.site-preview {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 16px var(--gutter) var(--gutter);
  background: var(--canvas);
}
.preview-label, .section-title, .version-heading, .past-actions { justify-content: space-between; }
.preview-label { color: var(--quiet); }
.preview-label .text-button { flex: none; }
.site-preview iframe, .site-preview .preview-fallback {
  flex: 1;
  min-height: 0;
  width: 100%;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
}
.preview-fallback {
  display: grid;
  align-content: center;
  justify-items: center;
  gap: 12px;
  text-align: center;
  overflow: auto;
  overflow-wrap: anywhere;
  padding: 24px;
  color: var(--quiet);
}
.preview-fallback svg { color: var(--accent); }
.preview-fallback button svg { color: inherit; }
.preview-fallback p { margin: 0; }
.preview-fallback h2 { font-size: 18px; color: var(--ink); }
.versions { border-left: 1px solid var(--line); padding: 16px 24px 24px; overflow: auto; }
.section-title { min-height: 34px; }
small { font-size: 12px; color: var(--quiet); line-height: 18px; font-variant-numeric: tabular-nums; }
.releases { margin: 8px 0 16px; }
.version-entry { display: flex; flex-direction: column; gap: 8px; text-align: left; padding: 16px 12px; width: 100%; }
.version-heading { min-height: 22px; }
.version-heading strong { font-weight: 650; }
.version-tag { flex: none; color: var(--accent); font-size: 12px; line-height: 22px; border-radius: 4px; background: var(--accent-soft); padding: 0 6px; }
.version-entry[aria-pressed="true"] { color: var(--accent); background: var(--accent-soft); box-shadow: inset 2px 0 var(--accent); }
.version-entry[aria-pressed="true"] small { color: var(--ink-2); }
.version-entry[aria-pressed="true"] .version-tag { background: var(--surface); }
.past-actions { margin-bottom: 16px; flex-wrap: wrap; }
.release-history + .site-meta { padding-top: 24px; border-top: 1px solid var(--line); }
.site-meta h2 { margin-bottom: 12px; }
.access-row { width: 100%; min-height: 40px; padding: 0; }
.access-row svg { color: var(--quiet); }
.access-row svg:last-child { margin-left: auto; }
.site-meta small { display: block; margin-top: 12px; line-height: 1.7; }
[data-layout="medium"] .site-work, [data-layout="compact"] .site-work { display: block; }
[data-layout="medium"] .site-preview { height: max(360px, 58%); }
[data-layout="medium"] .versions, [data-layout="compact"] .versions { border: none; }
[data-layout="compact"] .site-work { --gutter: 16px; }
[data-layout="compact"] .site-preview { padding-top: 4px; gap: 4px; height: clamp(304px, 40dvh, 360px); }
[data-layout="compact"] .preview-label, [data-layout="compact"] .version-heading { font-size: 14px; }
[data-layout="compact"] .text-button, [data-layout="compact"] .secondary-button { min-height: var(--tap-min); font-size: 14px; }
[data-layout="compact"] .primary-button { min-height: var(--tap-primary); font-size: 16px; }
[data-layout="compact"] .versions { border-top: 1px solid var(--line); padding: 16px; }
[data-layout="compact"] h2, [data-layout="compact"] .access-row { font-size: 16px; }
[data-layout="compact"] .access-row { min-height: 48px; }
[data-layout="compact"] .version-entry { gap: 4px; padding: 12px; }
[data-layout="compact"] .site-meta small { font-size: 14px; }
</style>
