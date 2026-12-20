<script setup lang="ts">
import 'element-plus/dist/index.css'
import './element-overrides.css'
import { computed, nextTick, onBeforeUnmount, onMounted, onUnmounted, provide, reactive, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { defineLazyView } from './asyncView'
import { registerUnsavedGuardKey } from './workbench/unsavedGuard'
import { ElDialog, ElTree } from 'element-plus'
import type { LoadFunction, TreeData } from 'element-plus/es/components/tree/src/tree.type'
import type TreeNode from 'element-plus/es/components/tree/src/model/node'
import SourceEditor from './SourceEditor.vue'
import { createProjectTreeReader, projectTreeReaderKey } from './tasks/projectTreeReader'
import type { SourceDoc } from './tasks/tasksApi'
const WorkspaceManager = defineLazyView(() => import('./WorkspaceManager.vue'))
const PersonalSettings = defineLazyView(() => import('./PersonalSettings.vue'))
const SiteManager = defineLazyView(() => import('./SiteManager.vue'))
const TasksWorkspaceView = defineLazyView(() => import('./tasks/TasksWorkspaceView.vue'))
const TaskFormDialog = defineLazyView(() => import('./tasks/TaskFormDialog.vue'))
const FileShareDialog = defineLazyView(() => import('./FileShareDialog.vue'))
import { api, raw, fileUrl, onSessionExpired, previewUrl, isHighRiskTag, securityCategoryLabel, securitySourceLabel, type FileNode, type Me, type SearchHit, type SecurityScanInfo, type Workspace } from './api'
import { confirmAction, promptName } from './dialog'
import { assetOrigin, isDesktopShell } from './platform'
import { consumeLocalWrite, desktopIpcAvailable, desktopOffline, openExternal, resolveDesktopSaveConflict } from './desktop/bridge'
import { desktopAccessStatus, sessionLogout, type DesktopAccessStatus } from './desktop/session'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import { desktopMediaUrl, downloadDesktopAsset } from './desktop/assets'
import { type RevisionSynced, matchingRevision } from './desktop/revisions'
import { flushEditorBuffers, recoverDesktopEdit, storeDesktopEdit } from './desktop/editorRecovery'
import { useUnsyncedGuard } from './desktop/unsyncedGuard'
import { useContainerWidth } from './composables/useContainerMetrics'
import UnsyncedGuardDialog from './desktop/UnsyncedGuardDialog.vue'
import DesktopUpdateBanner from './desktop/DesktopUpdateBanner.vue'
import { startDesktopUpdateMonitor } from './desktop/updates'
import {
  exportSyncDrafts,
  setOfflineWorkspaces,
  syncNow,
  localSearch,
  syncStatuses,
  type SyncStatus,
} from './desktop/sync'
import {
  conflictLabel,
  defaultConflictCopyName,
  listConflicts,
  readConflictContents,
  resolveConflict,
  type ConflictContents,
  type ConflictItem,
} from './desktop/conflicts'
import { readCachedRevisionText } from './desktop/revisions'
import { renderPreviewHtml, collectImageReferences, PREVIEW_SANDBOX } from './desktop/preview'
import { createScrollSyncController, elementScrollRatio, setElementScrollRatio } from './scrollSync'
import { errorText } from './desktop/errors'
import MobileTabBar from './mobile/MobileTabBar.vue'
import MobileTopBar from './mobile/MobileTopBar.vue'
import BottomSheet from './mobile/BottomSheet.vue'
import MobileEditorToolbar, { type EditorToolbarAction } from './mobile/MobileEditorToolbar.vue'
import MobileDocActionsSheet from './mobile/MobileDocActionsSheet.vue'
import MobileMoveSheet from './mobile/MobileMoveSheet.vue'
import MobileSelectionBar from './mobile/MobileSelectionBar.vue'
import {
  computeDropPosition,
  computeSiblingReorderBeforeId,
  moveNodePosition,
} from './workbench/treeMove'
import { AbortableGeneration, TreeGenerationGuard } from './workbench/requestGuards'
import PreviewContentViewer from './preview/PreviewContentViewer.vue'
import HtmlInteractivePreview from './preview/HtmlInteractivePreview.vue'
import {
  getHtmlPreviewMeta,
  type HtmlPreviewMeta,
  type HtmlPreviewViewMode,
} from './preview/htmlPreview'
import SelectionCommentPopover from './preview/SelectionCommentPopover.vue'
import ThreadHoverPreview from './preview/ThreadHoverPreview.vue'
import { type PreviewContentPayload } from './preview/documentEnhancer'
import { applyPreviewEnhancements } from './preview/renderPreviewEnhancements'
import {
  attachAnnotationLayer,
  type AnnotationHoverEvent,
  type AnnotationLayer,
  type AnnotationSelection,
  type ClientRectLike,
} from './preview/annotationLayer'
const DiscussionPanel = defineLazyView(() => import('./DiscussionPanel.vue'))
const HistoryDrawer = defineLazyView(() => import('./HistoryDrawer.vue'))
const ConflictDiffDialog = defineLazyView(() => import('./ConflictDiffDialog.vue'))
import { createDiscussion, listDiscussions, revisionFromTag, type AnchorRequest } from './discussions'
import {
  defaultDuplicateName,
  duplicateRevision,
  formatTimestamp,
  historicalPreviewUrl,
  listRevisions,
  readRevisionBlobUrl,
  readRevisionText,
  restoreRevision,
  revisionContentUrl,
  RevisionActionError,
  type DuplicateRevisionResponse,
  type RestoreRevisionResponse,
  type RevisionItem,
} from './revisions'
import { layoutState } from './mobile/layout'
import {
  canEditAssetMetadata,
  canHaveChildNodes,
  canonicalDeepLinkPath,
  isTextNodeKind,
  readSelectedNodeSource,
} from './workbench/fileKind'
import { useSidebarResize } from './workbench/sidebarResize'
import { guardedRouteWrite, resolvedRoutePath, RouteApplicationQueue } from './workbench/routeApplication'
import { collectPreviewImageMap } from './workbench/previewImages'

const props = defineProps<{ me: Me; desktopInstance?: string; desktopAccess?: DesktopAccessStatus }>()
const projectTree = createProjectTreeReader()
provide(projectTreeReaderKey, projectTree)
const unsubscribeProjectTree = onSessionExpired(projectTree.clear)
onBeforeUnmount(() => {
  clearHtmlScanTimer()
  unsubscribeProjectTree()
  projectTree.clear()
})
const emit = defineEmits<{ logout: []; desktopAccess: [status: DesktopAccessStatus]; editorBufferChanged: []; profileChanged: [userId: string, displayName: string]; settingsAccessChanged: [] }>()
const route = useRoute()
const router = useRouter()
// 路由应用按代次串行：快速 A -> B 时 B 一定排队重跑，A 的过期结果不得写回选中项/正文/URL。
const routeApplications = new RouteApplicationQueue()
const routeReady = ref(false)
const isCompact = computed(() => layoutState.level === 'compact')
const keyboardOpen = computed(() => layoutState.keyboardOpen)
type MobileSheet = 'account' | 'document' | 'node' | 'move' | 'site' | null
const mobileSheet = ref<MobileSheet>(null)
const sheetNode = ref<FileNode | null>(null)
const moveTargetNode = ref<FileNode | null>(null)
const sheetSiblings = ref<Pick<FileNode, 'id'>[]>([])
const openThreadCount = ref(0)
const treeRef = ref<InstanceType<typeof ElTree> | null>(null)
const contentViewer = ref<PreviewContentPayload | null>(null)

// 面板切换、文件选中和路由恢复可能在同一交互里先后发起多次导航。
// 统一串行排队，并在回调内实时读取 currentRoute.query，避免各导航基于过期快照
// 互相覆盖 panel / path。
let navigationQueue: Promise<unknown> = Promise.resolve()
function queueNavigation(task: () => Promise<unknown>): Promise<unknown> {
  navigationQueue = navigationQueue.then(task, task)
  return navigationQueue
}
function currentQuery() {
  return { ...router.currentRoute.value.query }
}
const workspaces = ref<Workspace[]>([])
const defaultWorkspaceId = ref(props.me.defaultWorkspaceId)
const workspaceId = ref(defaultWorkspaceId.value)
let workspaceGeneration = 0
const selected = ref<FileNode | null>(null)
const source = ref('')
const savedSource = ref('')
const fileTag = ref('')
const rootId = ref('')
// 已加载树节点的 id -> 相对路径，用于深链定位时优先复用树数据、避免逐级网络请求。
const loadedNodePaths = new Map<string, string>()
// 树请求与工作空间绑定：切换空间或重建树后，旧请求返回的节点不得写回当前缓存（SOL-R1-22）。
const treeGuard = new TreeGenerationGuard()
const treeKey = ref(0)
const expandedNodeIds = new Set<string>()
const restoredExpandedKeys = ref<string[]>([])
type Panel = 'tree' | 'source' | 'preview' | 'split'
const currentPanel = computed<Panel>({
  get: () => {
    const value = typeof route.query.panel === 'string' ? route.query.panel : ''
    if (value === 'source' || value === 'preview' || value === 'split' || value === 'tree') return value
    return selected.value && selected.value.kind !== 0 ? 'preview' : 'tree'
  },
  set: value => {
    historyOpen.value = false
    queueNavigation(() => {
      const query = currentQuery()
      delete query.rev
      delete query.compare
      if (value === 'tree') delete query.panel
      else query.panel = value
      return router.replace({ query })
    })
  }
})
const fileSidebarCollapsed = ref(false)
const previewTheme = ref<'light' | 'dark'>('light')
const previewWide = ref(false)
const previewFullscreen = ref(false)
const editorToolbarRef = ref<HTMLElement | null>(null)
const editorMoreWrapRef = ref<HTMLElement | null>(null)
const editorMoreTriggerRef = ref<HTMLButtonElement | null>(null)
const editorMoreOpen = ref(false)
const { isNarrow: editorToolbarNarrow } = useContainerWidth(editorToolbarRef, { threshold: 560, hysteresis: 12 })
const editorMoreHasActive = computed(() =>
  ((currentPanel.value === 'preview' || currentPanel.value === 'split')
    && (previewTheme.value === 'dark' || previewWide.value || previewFullscreen.value))
  || historyOpen.value,
)
function closeEditorMore(restoreFocus = false) {
  if (!editorMoreOpen.value) return
  editorMoreOpen.value = false
  if (restoreFocus) editorMoreTriggerRef.value?.focus()
}
watch([editorToolbarNarrow, () => selected.value?.id], () => {
  editorMoreOpen.value = false
})
const busy = ref(false)
const message = ref('')
const error = ref('')
const shell = isDesktopShell()
let unlistenRevision: UnlistenFn | undefined
let revisionListenerDisposed = false
const offlineNow = computed(desktopOffline)
const pendingOps = ref(0)
const syncStatusList = ref<SyncStatus[]>([])
const offlineScope = ref<string[]>([])
const scopeDirty = ref(false)
const scopeBusy = ref(false)
const conflictItems = ref<ConflictItem[]>([])
const conflictOpen = ref(false)
const desktopConflictOpen = ref(false)
const desktopConflictItem = ref<ConflictItem | null>(null)
const desktopConflictData = ref<ConflictContents | null>(null)
const desktopConflictLoading = ref(false)
const desktopConflictBusy = ref(false)
const desktopConflictError = ref('')
/** 每个冲突的目标文件名草稿：另存副本与同名冲突改名都使用用户可编辑的值。 */
const conflictNameDrafts = reactive<Record<string, string>>({})
const syncBusy = ref(false)
let syncTimer: ReturnType<typeof setInterval> | null = null
let stopUpdateMonitor: (() => void) | null = null
const searchQuery = ref('')
const searchTag = ref('')
const searchType = ref('')
const searchHits = ref<SearchHit[]>([])
const searchOpen = ref(false)
const searchFilterOpen = ref(false)
const searchRan = ref(false)
const searchError = ref('')
const SEARCH_SCOPES = [
  ['', '全部'],
  ['workspace', '工作空间'],
  ['markdown', 'Markdown'],
  ['html', 'HTML'],
  ['image', '图片'],
  ['asset', '附件'],
  ['site', '站点'],
] as const
interface FileIndex { revisionId: string; textIndexed: boolean; generationState: string;
  summary: string | null; tags: string[]; model: string | null; securityScan?: SecurityScanInfo }
type NodeDetail = Omit<FileNode, 'path' | 'isLeaf'> & { path?: string }
const fileIndex = ref<FileIndex | null>(null)
const indexError = ref('')
let indexRequestVersion = 0
type SiteManagerHandle = { openFor: (siteId: string) => Promise<void> | void; show: () => Promise<void> | void }
const siteManager = ref<SiteManagerHandle | null>(null)
type Area = 'knowledge' | 'tasks' | 'sites' | 'settings'
const taskDocument = ref<SourceDoc | null>(null)
interface SiteItem { id: string; title: string; description: string; tags: string[];
  isPublic: boolean; currentReleaseId: string | null; role: number }
const area = computed<Area>(() => {
  if (route.meta.area === 'tasks') return 'tasks'
  if (route.name === 'sites') return 'sites'
  if (route.name === 'settings') return 'settings'
  return 'knowledge'
})
const knowledgeSidebarResize = useSidebarResize({
  storageKey: 'cairn.sidebarWidth.knowledge',
  disabled: () => area.value !== 'knowledge' || isCompact.value || fileSidebarCollapsed.value,
})
const knowledgeSidebarStyle = computed(() =>
  !isCompact.value && !fileSidebarCollapsed.value
    ? { width: `${knowledgeSidebarResize.width.value}px` }
    : undefined,
)
const sites = ref<SiteItem[]>([])
const siteId = ref('')
const sitePanel = computed<'list' | 'preview'>({
  get: () => {
    // 手机端按路由参数区分“站点列表 / 站点详情”，避免旧 panel query 让返回列表时停在空预览。
    if (isCompact.value) {
      if (route.query.panel === 'list') return 'list'
      return route.params.siteId ? 'preview' : 'list'
    }
    if (route.query.panel === 'list') return 'list'
    if (route.query.panel === 'preview') return 'preview'
    return route.params.siteId ? 'preview' : 'list'
  },
  set: value => {
    queueNavigation(() => {
      const query = currentQuery()
      query.panel = value
      return router.replace({ query })
    })
  }
})
const sitePreviewUrl = ref('')
const siteError = ref('')
let sitePreviewVersion = 0
const createOpen = ref(false)
const createType = ref<'markdown' | 'html'>('markdown')
const createName = ref('')
const metadataOpen = ref(false)
const metadataDescription = ref('')
const metadataTags = ref('')
const moveOpen = ref(false)
const moveName = ref('')
const renameTarget = ref<FileNode | null>(null)
const contextMenu = ref<{ x: number; y: number; node: FileNode } | null>(null)
const contextMenuElement = ref<HTMLElement | null>(null)
let contextMenuReturnFocus: HTMLElement | null = null
const workspaceMenuOpen = ref(false)
const imageInput = ref<HTMLInputElement | null>(null)
const assetInput = ref<HTMLInputElement | null>(null)
const textInput = ref<HTMLInputElement | null>(null)
const resourceMenu = ref<HTMLDetailsElement | null>(null)
type FileShareDialogHandle = { show: (node: FileNode | null, workspaceId: string, name?: string) => Promise<void> | void }
const fileShareDialog = ref<FileShareDialogHandle | null>(null)
const actionParent = ref<FileNode | null>(null)
const replacingImage = ref(false)
const lastTextPath = ref('')
const sourceEditor = ref<InstanceType<typeof SourceEditor> | null>(null)
const previewFrame = ref<HTMLIFrameElement | null>(null)
let previewScrollWindow: Window | null = null
let previewScrollDocument: Document | null = null
const scrollSync = createScrollSyncController((target, ratio) => {
  if (target === 'preview') {
    return setElementScrollRatio(previewScrollElement(), ratio)
  }
  return sourceEditor.value?.scrollToRatio(ratio) ?? false
})

const workspace = computed(() => workspaces.value.find(item => item.id === workspaceId.value))
const canWrite = computed(() => Boolean(workspace.value))
const canShare = computed(() => Boolean(workspace.value) && !shell)
const canModerate = computed(() => Boolean(workspace.value))
const discussionRevision = computed(() => revisionFromTag(fileTag.value))
const discussionOffline = computed(() => shell && offlineNow.value)
const showDiscussion = ref(false)
const pendingSelection = ref<{ quote: string; anchor: AnchorRequest } | null>(null)
const activeThreadId = ref<string | null>(null)
type DiscussionPanelHandle = { load: () => Promise<void> | void; isReanchoring: boolean }
const discussionPanel = ref<DiscussionPanelHandle | null>(null)
let annotationLayer: AnnotationLayer | null = null
const commentPopoverMode = ref<'hidden' | 'prompt' | 'compose'>('hidden')
const floatingSelection = ref<{ quote: string; anchor: AnchorRequest; rect?: ClientRectLike } | null>(null)
const floatingBusy = ref(false)
const floatingError = ref('')
const hoveredThread = ref<AnnotationHoverEvent | null>(null)
let hoverHideTimer: number | undefined

const historyOpen = ref(false)
const historyInitialRevId = ref<string | null>(null)
const historyInitialCompareId = ref<string | null>(null)
const currentRevisionNumber = ref<number | null>(null)
let revisionBadgeVersion = 0
const viewedRevision = ref<RevisionItem | null>(null)
const viewedRevisionText = ref('')
const viewedImageUrl = ref('')
let inspectVersion = 0
const historyOffline = computed(() => shell && offlineNow.value)

const saveConflictOpen = ref(false)
const saveConflictLoading = ref(false)
const saveConflictBusy = ref(false)
const saveConflictError = ref('')
const saveConflictTarget = ref<{
  workspaceId: string
  node: FileNode
  conflictId: string | null
  etag: string
  content: string
} | null>(null)
let saveConflictReadVersion = 0

const dirty = computed(() => !!selected.value && isTextNodeKind(selected.value.kind) && source.value !== savedSource.value)
watch(() => selected.value && ({
  instanceId: props.desktopInstance ?? '',
  workspaceId: workspaceId.value,
  nodeId: selected.value.id,
  buffer: dirty.value ? { filePath: selected.value.path, content: source.value, etag: fileTag.value } : null,
}), (next, previous) => {
  if (!shell || !desktopIpcAvailable()) return
  if (previous?.instanceId && previous.buffer && (!next || next.nodeId !== previous.nodeId ||
    next.workspaceId !== previous.workspaceId || next.instanceId !== previous.instanceId)) {
    if (previous.instanceId === props.desktopInstance) {
      void persistEditor({ ...previous, buffer: null })
    }
  }
  if (next?.instanceId && (next.buffer || (previous?.buffer && previous.nodeId === next.nodeId &&
    previous.workspaceId === next.workspaceId && previous.instanceId === next.instanceId))) {
    void persistEditor(next)
  }
}, { flush: 'post' })

async function persistEditor(snapshot: Parameters<typeof storeDesktopEdit>[0]) {
  try {
    await storeDesktopEdit(snapshot)
    if (props.desktopAccess !== 'online') emit('editorBufferChanged')
  } catch (cause) { error.value = errorText(cause) }
}

const hasFile = computed(() => selected.value && selected.value.kind !== 0)
const fileIsText = computed(() => isTextNodeKind(selected.value?.kind))
const selectedPreview = computed(() => {
  if (!selected.value) return ''
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return historicalPreviewUrl(
      workspaceId.value,
      selected.value.id,
      viewedRevision.value.id,
      previewTheme.value,
      previewWide.value,
    )
  }
  return previewUrl(workspaceId.value, selected.value.path) +
    `?${new URLSearchParams({ v: fileTag.value, theme: previewTheme.value, wide: String(previewWide.value) })}`
})
const currentSyncStatus = computed(() =>
  syncStatusList.value.find(item => item.id === workspaceId.value))
// 未固定离线的空间没有本地正文副本，图片与内嵌资源必须走网络（§7.1）。
const offlinePinned = computed(() => (currentSyncStatus.value?.syncMode ?? 'none') !== 'none')
const leaseExpired = computed(() => !!currentSyncStatus.value
  && !currentSyncStatus.value.offlineAvailable
  && !!currentSyncStatus.value.lastVerifiedAt)
const currentRevoked = computed(() => currentSyncStatus.value?.localState === 'revoked')
// 本地协议只在「已固定离线且租约有效」时可用；否则改用 IPC 取图（§9.2）。
const imageFallback = ref(false)
const imageHostedLocally = computed(() =>
  offlinePinned.value && !leaseExpired.value && !imageFallback.value)
// 预览里的相对图片由界面通过已认证通道取回并内联为 data URL，
// 这样在线（含未固定离线）与离线（缓存回退）都能显示（§9.2）。
const previewImages = ref<Record<string, string>>({})
// 每次刷新/切换/卸载都会 abort 前一轮在途图片请求，过期回调不得写回新文档（SOL-R1-22）。
const previewImageRefresher = new AbortableGeneration()
const desktopPreviewHtml = computed(() => {
  if (!selected.value) return ''
  // 自定义协议统一用 localhost 主机：Windows/WebView2 会改写为
  // http://cairn-asset.localhost/ws/...，Rust 侧按同样规则解析（§9.2）。
  const base = offlinePinned.value
    ? `${assetOrigin()}ws/${workspaceId.value}/node/${selected.value.id}/`
    : ''
  const htmlSource = viewedRevision.value && !viewedRevision.value.isCurrent
    ? viewedRevisionText.value
    : savedSource.value
  return renderPreviewHtml(htmlSource, selected.value.kind, previewTheme.value,
    base, previewImages.value)
})

const htmlPreviewMode = ref<HtmlPreviewViewMode>('interactive')
const htmlPreviewMeta = ref<HtmlPreviewMeta | null>(null)
const htmlPreviewMetaBusy = ref(false)
const htmlPreviewMetaError = ref('')
const htmlFallbacks = new Map<string, string>()
const htmlFallbackReason = ref('')
const pendingScrollThreadId = ref<string | null>(null)
let htmlPreviewLoadVersion = 0
let htmlScanTimer: number | undefined
let htmlAutoRetryCount = 0

const activeHtmlRevisionId = computed(() => {
  if (!selected.value || selected.value.kind !== 2) return null
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return viewedRevision.value.id
  return revisionFromTag(fileTag.value) || selected.value.currentRevisionId || null
})

const htmlPreviewKey = computed(() => JSON.stringify([workspaceId.value, selected.value?.id, activeHtmlRevisionId.value]))

const htmlIsOfflineLocked = computed(() => shell && (offlineNow.value || !navigator.onLine))
const htmlInteractiveAllowed = computed(() =>
  selected.value?.kind === 2
  && !htmlIsOfflineLocked.value
  && !htmlFallbackReason.value
  && !!htmlPreviewMeta.value
  && htmlPreviewMeta.value.recommendedChannel === 'viewer_isolated',
)
const effectiveHtmlMode = computed<HtmlPreviewViewMode>(() =>
  selected.value?.kind === 2 && htmlInteractiveAllowed.value && htmlPreviewMode.value === 'interactive'
    ? 'interactive'
    : 'annotated',
)
const htmlStatusBanner = computed<{ tone: 'info' | 'warn' | 'danger'; text: string; canRefresh?: boolean } | null>(() => {
  if (selected.value?.kind !== 2) return null
  if (htmlIsOfflineLocked.value) {
    return { tone: 'warn', text: '离线模式仅提供静态安全视图，请联网后查看交互内容。' }
  }
  if (htmlFallbackReason.value) {
    const reason = htmlFallbackReason.value
    const text = reason === 'delivery_failed' ? '交互预览加载失败'
      : reason === 'external_resources' ? '文档引用了外部资源'
      : reason === 'ticket_rejected' ? '服务端拒绝了交互预览' : '交互预览不可用'
    return { tone: 'warn', text: text + '，已切换到静态安全视图。' }
  }
  if (htmlPreviewMetaError.value) {
    return { tone: 'danger', text: htmlPreviewMetaError.value, canRefresh: true }
  }
  const meta = htmlPreviewMeta.value
  if (!meta) return null
  switch (meta.fallbackReason) {
    case 'restricted':
      return { tone: 'warn', text: '受限内容仅提供静态只读安全预览。' }
    case 'high_risk_content':
      return { tone: 'danger', text: '检测到高危内容，已锁定无脚本安全视图。' }
    case 'scan_pending':
      return { tone: 'info', text: '正在进行安全扫描与索引，扫描通过后将启用交互预览。', canRefresh: true }
    case 'scan_failed':
      return { tone: 'warn', text: '安全扫描未通过或已失败，当前显示静态安全视图。', canRefresh: true }
    case 'viewer_origin_unconfigured':
      return { tone: 'warn', text: '当前访问地址无法建立交互预览，显示静态安全视图。' }
    case 'external_resources':
      return { tone: 'info', text: '文档引用了外部资源，显示静态安全视图。' }
    case 'asset_limit_exceeded':
    case 'file_too_large':
      return { tone: 'warn', text: '文档体积或资源引用超出交互限制，当前显示静态安全视图。' }
    default:
      return null
  }
})

function clearHtmlScanTimer() {
  if (htmlScanTimer !== undefined) {
    window.clearTimeout(htmlScanTimer)
    htmlScanTimer = undefined
  }
}

function resetHtmlPreviewState() {
  clearHtmlScanTimer()
  htmlAutoRetryCount = 0
  htmlPreviewLoadVersion++
  htmlPreviewMeta.value = null
  htmlFallbackReason.value = ''
  htmlPreviewMetaError.value = ''
  htmlPreviewMetaBusy.value = false
  pendingScrollThreadId.value = null
  htmlPreviewMode.value = 'interactive'
}

function setHtmlPreviewMode(mode: HtmlPreviewViewMode) {
  if (mode === 'interactive' && !htmlInteractiveAllowed.value) return
  htmlPreviewMode.value = mode
}

function onRequestAnnotatedView(threadId?: string) {
  if (threadId) {
    activeThreadId.value = threadId
    pendingScrollThreadId.value = threadId
  }
  htmlPreviewMode.value = 'annotated'
}

function onActivateDiscussionThread(threadId: string) {
  activeThreadId.value = threadId
  if (selected.value?.kind !== 2 || effectiveHtmlMode.value === 'annotated') {
    annotationLayer?.scrollToThread(threadId)
  }
}

function onHtmlInteractiveFallback(reason = 'delivery_failed') {
  htmlFallbacks.set(htmlPreviewKey.value, reason)
  htmlFallbackReason.value = reason
  htmlPreviewMode.value = 'annotated'
  void loadHtmlPreviewMeta({ force: true, preserveMode: true })
}

async function loadHtmlPreviewMeta(options: { force?: boolean; preserveMode?: boolean } = {}) {
  const node = selected.value
  if (!node || node.kind !== 2 || area.value !== 'knowledge') {
    resetHtmlPreviewState()
    return
  }
  if (htmlIsOfflineLocked.value) {
    clearHtmlScanTimer()
    htmlPreviewMeta.value = null
    htmlPreviewMetaError.value = ''
    htmlPreviewMode.value = 'annotated'
    return
  }
  clearHtmlScanTimer()
  if (options.force) htmlAutoRetryCount = 0
  const seq = ++htmlPreviewLoadVersion
  const targetWorkspace = workspaceId.value
  const targetRev = activeHtmlRevisionId.value
  htmlPreviewMetaBusy.value = true
  htmlPreviewMetaError.value = ''
  try {
    const meta = await getHtmlPreviewMeta(targetWorkspace, node.id, targetRev)
    if (seq !== htmlPreviewLoadVersion || workspaceId.value !== targetWorkspace || selected.value?.id !== node.id) return
    htmlPreviewMeta.value = meta
    if (meta.recommendedChannel === 'sanitized_only') {
      htmlPreviewMode.value = 'annotated'
      if (meta.fallbackReason === 'scan_pending' && htmlAutoRetryCount < 2) {
        const delay = htmlAutoRetryCount === 0 ? 4000 : 8000
        htmlAutoRetryCount++
        htmlScanTimer = window.setTimeout(() => {
          void loadHtmlPreviewMeta({ preserveMode: true })
        }, delay)
      }
    } else if (!options.preserveMode && !htmlFallbackReason.value) {
      htmlPreviewMode.value = 'interactive'
    }
  } catch (cause) {
    if (seq !== htmlPreviewLoadVersion) return
    htmlPreviewMeta.value = null
    htmlPreviewMetaError.value = errorText(cause, '无法读取 HTML 交互预览策略。')
    htmlPreviewMode.value = 'annotated'
  } finally {
    if (seq === htmlPreviewLoadVersion) htmlPreviewMetaBusy.value = false
  }
}

watch(
  () => [area.value, workspaceId.value, selected.value?.id, selected.value?.kind, activeHtmlRevisionId.value, htmlIsOfflineLocked.value] as const,
  ([nextArea, , nextId, nextKind]) => {
    if (nextArea !== 'knowledge' || !nextId || nextKind !== 2) {
      resetHtmlPreviewState()
      return
    }
    htmlAutoRetryCount = 0
    htmlFallbackReason.value = htmlFallbacks.get(htmlPreviewKey.value) ?? ''
    htmlPreviewMode.value = htmlFallbackReason.value ? 'annotated' : 'interactive'
    void loadHtmlPreviewMeta()
  },
  { immediate: true },
)

watch(effectiveHtmlMode, mode => {
  if (mode === 'interactive') {
    annotationLayer?.detach()
    annotationLayer = null
    clearFloatingPopovers()
  }
})
const selectedImageObjectUrl = ref('')
function previewMediaUrl(node: FileNode) {
  const base = `/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}/preview-media`
  return viewedRevision.value && !viewedRevision.value.isCurrent
    ? `${base}?revisionId=${encodeURIComponent(viewedRevision.value.id)}` : base
}
const selectedImage = computed(() => {
  if (!selected.value) return ''
  if (selected.value.previewOnly) return previewMediaUrl(selected.value)
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return viewedImageUrl.value
  }
  if (isDesktopShell()) {
    if (imageHostedLocally.value) {
      return `${assetOrigin()}ws/${workspaceId.value}/node/${selected.value.id}` +
        `?rev=${encodeURIComponent(fileTag.value)}`
    }
    return selectedImageObjectUrl.value
  }
  return fileUrl(workspaceId.value, selected.value.path) + `?v=${encodeURIComponent(fileTag.value)}`
})
const selectedSite = computed(() => sites.value.find(item => item.id === siteId.value))

const mediaFailed = ref(false)
const assetExtension = computed(() => (selected.value?.name ?? '').toLowerCase().split('.').pop() ?? '')
const assetIsViewableDocument = computed(() => assetExtension.value === 'pdf')
const assetIsMedia = computed(() => ['mp4', 'mp3', 'm4a'].includes(assetExtension.value))
const assetIsAttachment = computed(() =>
  !assetIsViewableDocument.value && !assetIsMedia.value)
const assetIsArchivedOrDesign = computed(() =>
  ['zip', 'rar', '7z', 'tar', 'gz', 'tgz', 'psd', 'ai', 'sketch', 'fig', 'dwg'].includes(assetExtension.value))
const selectedAssetUrl = computed(() => {
  if (!selected.value) return ''
  if (selected.value.previewOnly) return assetIsMedia.value ? previewMediaUrl(selected.value) : ''
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return revisionContentUrl(workspaceId.value, viewedRevision.value.id)
  }
  return fileUrl(workspaceId.value, selected.value.path) + `?v=${encodeURIComponent(fileTag.value)}`
})
const selectedMediaUrl = computed(() => shell && selected.value
  ? desktopMediaUrl(workspaceId.value, selected.value.id, fileTag.value, !!selected.value.previewOnly,
    viewedRevision.value?.isCurrent === false ? viewedRevision.value.id : undefined)
  : selectedAssetUrl.value)

async function downloadSelectedAsset() {
  if (!selected.value || selected.value.previewOnly) return
  try { await downloadDesktopAsset(selectedAssetUrl.value, selected.value.name) }
  catch (cause) { error.value = errorText(cause) }
}
function openViewer(): void {
  const node = selected.value
  if (!node) return
  const revId = viewedRevision.value && !viewedRevision.value.isCurrent ? viewedRevision.value.id : null
  if (shell) {
    void queueNavigation(() => router.push({ name: 'viewer', query: {
      workspaceId: workspaceId.value, fileId: node.id, revisionId: revId ?? undefined,
    } }))
    return
  }
  const revQuery = revId ? `&revisionId=${encodeURIComponent(revId)}` : ''
  window.open(
    `/viewer?workspaceId=${encodeURIComponent(workspaceId.value)}&fileId=${encodeURIComponent(node.id)}${revQuery}`,
    '_blank', 'noopener,noreferrer')
}

watch(() => [selected.value?.id, fileTag.value, viewedRevision.value?.id], () => { mediaFailed.value = false })
// 手机端“文件树 → 文档详情”的层级：知识库根路由为导航页，文件路由为详情页；
// panel=tree 的旧链接仍然显示文件树，保持既有 URL 兼容。
const showMobileTree = computed(() => area.value === 'knowledge'
  && (route.name === 'knowledge' || route.query.panel === 'tree'))
const mobileTitle = computed(() => {
  if (area.value === 'tasks') return '任务'
  if (area.value === 'settings') return '个人设置'
  if (area.value === 'sites') return selectedSite.value?.title ?? '站点'
  return showMobileTree.value ? '知识库' : selected.value?.name ?? '知识库'
})
const mobileSubtitle = computed(() => area.value === 'knowledge' && showMobileTree.value ? workspace.value?.name ?? '' : '')
const mobileShowBack = computed(() => (area.value === 'knowledge' && !showMobileTree.value)
  || (area.value === 'sites' && !!siteId.value))
const mobileBackLabel = computed(() => area.value === 'sites' ? '返回站点列表' : '返回文件树')

function clearSiteSelection() {
  siteId.value = ''
  sitePreviewVersion++
  sitePreviewUrl.value = ''
  siteError.value = ''
}

async function loadSites() {
  const initialWanted = typeof route.params.siteId === 'string' ? route.params.siteId : ''
  if (!initialWanted || initialWanted !== siteId.value) {
    clearSiteSelection()
  }
  try {
    sites.value = await api<SiteItem[]>('/v1/sites')
    if (route.name !== 'sites') return
    const wanted = typeof route.params.siteId === 'string' ? route.params.siteId : ''
    // /sites 默认停留在未选中状态，避免切换至站点时自动加载大型站点预览；仅当路由明确指定 siteId 时才选中。
    const candidate = wanted && sites.value.some(item => item.id === wanted) ? wanted : ''
    siteId.value = candidate
    if (wanted && !candidate)
      await queueNavigation(() => router.replace({ name: 'sites', params: { siteId: '' }, query: currentQuery() }))
    if (!candidate) {
      clearSiteSelection()
      return
    }
    // 手机端 panel=list 的旧链接只显示列表，不必再为选中的站点预取一次发布预览。
    if (isCompact.value && route.query.panel === 'list') {
      sitePreviewVersion++
      sitePreviewUrl.value = ''
      return
    }
    await loadSitePreview()
  } catch (cause) { siteError.value = errorText(cause) }
}

async function loadSitePreview() {
  const version = ++sitePreviewVersion
  sitePreviewUrl.value = ''
  siteError.value = ''
  if (!selectedSite.value?.currentReleaseId) return
  try {
    const result = await api<{ url: string }>(`/v1/sites/${siteId.value}/preview`, { method: 'POST' })
    if (version === sitePreviewVersion) sitePreviewUrl.value = result.url
  } catch (cause) {
    if (version === sitePreviewVersion) siteError.value = errorText(cause)
  }
}

async function selectSite(id: string) {
  if (route.name === 'sites' && route.params.siteId === id) {
    siteId.value = id
    sitePanel.value = 'preview'
    await loadSitePreview()
    return
  }
  await queueNavigation(() => router.push({
    name: 'sites', params: { siteId: id }, query: { ...currentQuery(), panel: 'preview' }
  }))
}

async function activateArea(next: Area) {
  workspaceMenuOpen.value = false
  contextMenu.value = null
  previewFullscreen.value = false
  if (next === area.value) return
  if (next === 'tasks') {
    await queueNavigation(() => router.push({ name: 'tasks' }))
    return
  }
  if (next === 'sites') {
    clearSiteSelection()
    await queueNavigation(() => router.push({ name: 'sites', params: { siteId: '' } }))
    return
  }
  if (next === 'settings') { await queueNavigation(() => router.push({ name: 'settings' })); return }
  const file = selected.value && selected.value.kind !== 0 ? selected.value : null
  await queueNavigation(() => router.push(file
    ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: file.id }, query: currentQuery() }
    : { name: 'knowledge', params: { workspaceId: workspaceId.value } }))
}

async function openSite() {
  const site = selectedSite.value
  if (!site?.currentReleaseId) return
  const desktopShell = isDesktopShell()
  const popup = desktopShell ? null : window.open('', '_blank')
  if (popup) popup.opener = null
  try {
    const result = await api<{ url: string }>(`/v1/sites/${site.id}/visit`, { method: 'POST' })
    if (desktopShell) await openExternal(result.url)
    else if (popup) popup.location.href = result.url
    else location.assign(result.url)
  } catch (cause) { popup?.close(); siteError.value = errorText(cause) }
}

function clearFeedback() { error.value = ''; message.value = '' }

let workspaceCatalogRequest = 0
async function loadWorkspaces(networkOnly = false) {
  const request = ++workspaceCatalogRequest
  const result = await api<{ workspaces: Workspace[]; defaultWorkspaceId: string }>('/v1/workspaces',
    networkOnly ? { networkOnly: true } : undefined)
  if (request !== workspaceCatalogRequest) return
  workspaces.value = result.workspaces
  defaultWorkspaceId.value = result.defaultWorkspaceId
  const wanted = typeof route.params.workspaceId === 'string' ? route.params.workspaceId : ''
  const next = !routeReady.value && workspaces.value.some(item => item.id === wanted)
    ? wanted
    : workspaces.value.some(item => item.id === workspaceId.value)
      ? workspaceId.value
      : defaultWorkspaceId.value || workspaces.value[0]?.id || ''
  if (next !== workspaceId.value && !dirty.value) {
    routeApplications.invalidate()
    resetWorkspace(next)
    if (routeReady.value) await syncWorkspaceRoute(next, true)
  }
}

async function archiveWorkspace(id: string) {
  if (id === workspaceId.value && dirty.value && !await confirmAction(
    '当前文档尚未保存，归档后将丢失这些修改。确定继续吗？', '放弃未保存的修改')) return false
  await api('/v1/workspaces/' + id + '/archive', { method: 'POST' })
  if (workspaceId.value === id) {
    routeApplications.invalidate()
    resetWorkspace(defaultWorkspaceId.value)
    await syncWorkspaceRoute(workspaceId.value, true)
  }
  await loadWorkspaces()
  return true
}

async function onWorkspaceCreated(id: string) {
  await loadWorkspaces()
  await switchWorkspace(id)
}

async function switchWorkspace(id: string, options: { navigate?: boolean; isStale?: () => boolean } = {}): Promise<boolean> {
  if (id === workspaceId.value) return true
  if (dirty.value && !await confirmAction('当前修改尚未保存。切换工作空间会丢失这些修改，确定继续吗？', '切换工作空间')) return false
  // 确认框期间的等待可能已被更新的导航 B 取代：不得再清空 B 的编辑器或改写 B 的工作空间。
  if (options.isStale?.()) return false
  resetWorkspace(id)
  if (options.navigate !== false) await syncWorkspaceRoute(id)
  return true
}

function resetWorkspace(id: string) {
  workspaceGeneration++
  treeGuard.setWorkspace(id)
  workspaceId.value = id
  pendingSelection.value = null
  contentViewer.value = null
  activeThreadId.value = null
  openThreadCount.value = 0
  closeSaveConflictDialog()
  saveConflictError.value = ''
  selected.value = null
  source.value = ''
  savedSource.value = ''
  fileTag.value = ''
  revisionBadgeVersion++
  currentRevisionNumber.value = null
  historyOpen.value = false
  historyInitialRevId.value = null
  historyInitialCompareId.value = null
  clearHistoricalInspection()
  fileIndex.value = null; indexError.value = ''; indexRequestVersion++
  lastTextPath.value = ''
  refreshTree({ preserve: false })
  clearFeedback()
}

async function syncWorkspaceRoute(id: string, replace = false) {
  if (area.value !== 'knowledge') return
  if (route.name === 'knowledge' && route.params.workspaceId === id) return
  await queueNavigation(() => {
    const target = { name: 'knowledge', params: { workspaceId: id } }
    return replace ? router.replace(target) : router.push(target)
  })
}

async function selectWorkspace(id: string) {
  if (await switchWorkspace(id)) workspaceMenuOpen.value = false
}

async function syncFileRoute(node: FileNode, isStale?: () => boolean) {
  if (area.value !== 'knowledge') return
  const isFile = node.kind !== 0
  const same = route.params.workspaceId === workspaceId.value
    && (isFile ? route.name === 'file' && route.params.fileId === node.id : route.name === 'knowledge')
  if (same) return
  await queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = currentQuery()
    delete query.rev
    delete query.compare
    if (isFile) { query.path = node.path; query.panel = 'preview' }
    else { delete query.path; delete query.panel }
    return router.push(isFile
      ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: node.id }, query }
      : { name: 'knowledge', params: { workspaceId: workspaceId.value }, query })
  }))
}

async function restoreFileRoute(isStale?: () => boolean) {
  const node = selected.value
  await queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = currentQuery()
    delete query.path
    if (node && node.kind !== 0) query.path = node.path
    else delete query.panel
    return router.replace(node && node.kind !== 0
      ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: node.id }, query }
      : { name: 'knowledge', params: { workspaceId: workspaceId.value }, query })
  }))
}

const MAX_NODE_DEPTH = 64

async function resolveNodePath(
  workspaceIdValue: string,
  nodeId: string,
  options: { authoritative?: boolean; networkOnly?: boolean } = {},
): Promise<string> {
  let root = rootId.value
  if (!root) {
    const tree = await api<{ parentId: string }>(`/v1/workspaces/${workspaceIdValue}/files/tree`, { networkOnly: options.networkOnly })
    root = tree.parentId
  }
  // URL 指向根文件夹时没有父链，返回空路径交给文件夹分支处理，
  // 不再误报「无法读取文件位置」后静默跳回知识库。
  if (nodeId === root) return ''
  // 深链失败回退时绕过缓存：另一端改名/移动后，缓存里的旧路径会让打开持续失败（SOL-R1-22）。
  if (!options.authoritative) {
    const cached = loadedNodePaths.get(nodeId)
    if (cached !== undefined) return cached
  }
  const names: string[] = []
  let current: string | null = nodeId
  for (let depth = 0; depth < MAX_NODE_DEPTH && current && current !== root; depth++) {
    const detail: NodeDetail = await api<NodeDetail>(
      `/v1/workspaces/${workspaceIdValue}/files/nodes/${current}`, { networkOnly: options.networkOnly })
    names.unshift(detail.name)
    current = detail.parentId ?? null
  }
  // 父链中断或层级过深时明确报错，不返回半截路径去写文件。
  if (current !== root) throw new Error('目录层级过深或父链不完整，无法读取文件位置')
  return names.join('/')
}

interface RouteSnapshot {
  area: string
  workspaceId: string
  fileId: string
}

function snapshotRoute(): RouteSnapshot {
  return {
    area: area.value,
    workspaceId: typeof route.params.workspaceId === 'string' ? route.params.workspaceId : '',
    fileId: typeof route.params.fileId === 'string' ? route.params.fileId : '',
  }
}

// 每次导航都取一份不可变快照并领取一个代次：后续 await 之后必须先确认代次仍是当前，
// 否则立即放弃，交给队列重跑最新路由（快速 A -> B 不丢 B、A 不覆盖 B）。
async function applyRoute() {
  if (!routeReady.value) return
  const snapshot = snapshotRoute()
  await routeApplications.apply(generation => applyRouteSnapshot(snapshot, generation))
}

// 文件路由只写一次：paths 可能来自路径复用重试后的权威结果，且被队列延后执行时
// 仍需确认代次仍是当前（SOL-R3-05）。
function writeOpenFileRoute(fileId: string, path: string, isStale?: () => boolean): Promise<unknown> {
  return queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = currentQuery()
    const validPanels = ['preview', 'source', 'split', 'history']
    const nextPanel = typeof query.panel === 'string' && validPanels.includes(query.panel)
      ? query.panel
      : 'preview'
    if (query.path === path && query.panel === nextPanel) return Promise.resolve()
    query.path = path
    query.panel = nextPanel
    return router.replace({
      name: 'file',
      params: { workspaceId: workspaceId.value, fileId },
      query
    })
  }))
}

async function applyRouteSnapshot(snapshot: RouteSnapshot, generation: number): Promise<void> {
  const isCurrent = () => routeApplications.isCurrent(generation)
  const isStale = () => !isCurrent()
  if (!isCurrent()) return
  try {
    if (snapshot.area === 'sites') { await loadSites(); return }
    if (snapshot.area !== 'knowledge') return
    const targetWorkspace = snapshot.workspaceId
    if (targetWorkspace && !workspaces.value.some(item => item.id === targetWorkspace)) {
      await restoreFileRoute(isStale)
      return
    }
    if (targetWorkspace && targetWorkspace !== workspaceId.value) {
      if (!await switchWorkspace(targetWorkspace, { navigate: false, isStale })) {
        if (isCurrent()) await restoreFileRoute(isStale)
        return
      }
      // 切换工作空间内部等待了确认框：期间 B 到达时 A 必须整体放弃。
      if (!isCurrent()) return
    } else if (!targetWorkspace && workspaceId.value) {
      await queueNavigation(() => {
        if (!isCurrent()) return Promise.resolve()
        const current = router.currentRoute.value
        return router.replace({
          name: current.name === 'file' ? 'file' : 'knowledge',
          params: { ...current.params, workspaceId: workspaceId.value },
          query: current.query
        })
      })
      return
    }
    if (!isCurrent()) return
    const fileId = snapshot.fileId
    if (!fileId) {
      if (selected.value && selected.value.kind !== 0) {
        if (dirty.value) await restoreFileRoute(isStale)
        else {
          // 文件夹确认弹窗等 await 之后 A 可能已过期：不得清空 B 的编辑器。
          if (!isCurrent()) return
          selected.value = null
          source.value = ''
          savedSource.value = ''
          fileTag.value = ''
          revisionBadgeVersion++
          currentRevisionNumber.value = null
          historyOpen.value = false
          clearHistoricalInspection()
          fileIndex.value = null; indexError.value = ''; indexRequestVersion++
          lastTextPath.value = ''
        }
      }
      return
    }
    if (selected.value?.id === fileId) {
      syncHistoryStateFromRoute()
      // 节点已打开也要校准 URL：路径复用重试把权威路径写进 selected 后，面板等导航
      // 仍可能带着旧的提示路径重放，这里用节点当前的规范路径收敛（SOL-R3-05）。
      if (selected.value.kind !== 0) {
        await writeOpenFileRoute(fileId, selected.value.path, isStale)
      }
      return
    }
    const detail: NodeDetail = await api<NodeDetail>(
      `/v1/workspaces/${workspaceId.value}/files/nodes/${fileId}`)
    if (!isCurrent()) return
    // 深链按节点 ID 打开：路径只能来自服务端一次 CTE 返回的权威地址（detail.path），
    // 绝不采信可能已被复用的 route.query.path / 旧树缓存（SOL-R2-04）。
    let path = canonicalDeepLinkPath(detail)
      ?? await resolveNodePath(workspaceId.value, fileId, { authoritative: true })
    if (!isCurrent()) return
    let outcome = await openNodeWithOptions({ ...detail, path, isLeaf: true },
      { preservePanel: true, isStale })
    if (!isCurrent()) return
    // 打开过程可能因路径复用重试解析出新的权威路径：后续 URL 写入必须使用这条路径。
    path = resolvedRoutePath(outcome, path)
    if (!outcome.opened && detail.kind !== 0) {
      // 打开失败可能源于并发移动：只允许按节点 ID 再做一次权威解析，仍然不允许使用提示路径。
      const computed = await resolveNodePath(workspaceId.value, fileId, { authoritative: true })
      if (!isCurrent()) return
      if (computed !== path) {
        path = computed
        outcome = await openNodeWithOptions({ ...detail, path, isLeaf: true },
          { preservePanel: true, isStale })
        if (!isCurrent()) return
        path = resolvedRoutePath(outcome, path)
      }
    }
    if (!outcome.opened) { if (isCurrent()) await restoreFileRoute(isStale); return }
    if (detail.kind !== 0) {
      syncHistoryStateFromRoute()
      await writeOpenFileRoute(fileId, path, isStale)
    }
  } catch (cause) {
    if (!isCurrent()) return
    error.value = errorText(cause)
    if (snapshot.fileId) await restoreFileRoute(isStale)
  }
}

function refreshTree(options: { preserve?: boolean; revealId?: string } = {}) {
  // 重建树即作废所有在途懒加载响应，防止旧分支在刷新后写回缓存。
  treeGuard.invalidate()
  expandedNodeIds.clear()
  if (options.preserve === false) {
    rootId.value = ''
    loadedNodePaths.clear()
  }
  if (options.preserve !== false) {
    document.querySelectorAll<HTMLElement>('.sidebar .el-tree-node.is-expanded[data-key]')
      .forEach(element => {
        const id = element.dataset.key
        if (id) expandedNodeIds.add(id)
      })
  }
  if (options.revealId) expandedNodeIds.add(options.revealId)
  restoredExpandedKeys.value = [...expandedNodeIds]
  treeKey.value++
}

const loadNode: LoadFunction = async (node, resolve) => {
  if (!workspaceId.value) { resolve([]); return }
  treeGuard.setWorkspace(workspaceId.value)
  const token = treeGuard.token()
  try {
    const parent = node.data as unknown as FileNode
    const parentId = node.level === 0 ? undefined : parent.id
    const path = `/v1/workspaces/${workspaceId.value}/files/tree` + (parentId ? `?parentId=${parentId}` : '')
    const response = await api<{ parentId: string; nodes: (Omit<FileNode, 'path' | 'isLeaf'> & { hasChildren: boolean })[] }>(path)
    // 空间切换或树重建后返回的旧响应直接丢弃，不得覆盖 rootId 与路径缓存。
    if (!treeGuard.isCurrent(token)) { resolve([]); return }
    if (node.level === 0) {
      rootId.value = response.parentId
      loadedNodePaths.clear()
    }
    const parentPath = node.level === 0 ? '' : parent.path
    const nodes = response.nodes.map(item => ({ ...item, parentId: response.parentId,
      path: parentPath ? `${parentPath}/${item.name}` : item.name, isLeaf: !item.hasChildren }))
    for (const item of nodes) loadedNodePaths.set(item.id, item.path)
    resolve(nodes as TreeData)
  } catch (cause) { error.value = errorText(cause); resolve([]) }
}

interface OpenNodeOutcome {
  opened: boolean
  /** Canonical path actually loaded after a path-reuse retry; callers write this back to the URL. */
  path?: string
}

function openNode(node: FileNode): Promise<OpenNodeOutcome> {
  return openNodeWithOptions(node)
}

async function openNodeWithOptions(node: FileNode,
  options: { preservePanel?: boolean; isStale?: () => boolean } = {}): Promise<OpenNodeOutcome> {
  const generation = workspaceGeneration
  const isStale = () => generation !== workspaceGeneration || options.isStale?.() === true
  if (selected.value?.id === node.id && selected.value.path === node.path) return { opened: true, path: node.path }
  if (dirty.value && !await confirmAction('当前修改尚未保存。打开其他文件会丢失这些修改，确定继续吗？', '打开文件')) return { opened: false }
  if (isStale()) return { opened: false }
  if (node.kind === 0) {
    selected.value = node; source.value = ''; savedSource.value = ''; fileTag.value = ''
    revisionBadgeVersion++; currentRevisionNumber.value = null; historyOpen.value = false
    clearHistoricalInspection()
    fileIndex.value = null; indexError.value = ''; indexRequestVersion++
    currentPanel.value = 'tree'; clearFeedback(); await syncFileRoute(node, isStale); return { opened: true }
  }
  return await loadSelected(node, { ...options, isStale })
}

async function loadSelected(node: FileNode,
  options: { discardDraft?: boolean; preservePanel?: boolean; isStale?: () => boolean } = {}): Promise<OpenNodeOutcome> {
  const generation = workspaceGeneration
  const isStale = () => generation !== workspaceGeneration || options.isStale?.() === true
  clearFeedback()
  clearFloatingPopovers()
  contentViewer.value = null
  historyOpen.value = false
  clearHistoricalInspection()
  busy.value = true
  try {
    let read = await readSelectedNodeSource(node, workspaceId.value, raw, fileUrl, node.id)
    if (isStale()) return { opened: false }
    if (read.nodeIdMismatch) {
      // 路径已指向另一个节点：按节点 ID 重新解析一次权威地址，并强制走网络读取，
      // 绝不把别的文件（含桌面缓存里的 pending revision）的正文/ETag 绑定到深链节点 ID（SOL-R3-04）。
      const canonical = await api<NodeDetail>(
        `/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, { networkOnly: true })
      if (isStale()) return { opened: false }
      const canonicalPath = canonical.path ?? await resolveNodePath(workspaceId.value, node.id, { authoritative: true })
      if (isStale()) return { opened: false }
      // 即使权威路径与提示路径相同也必须绕过缓存重读：桌面缓存可能在该路径上保存了
      // 另一个节点的本地修改，继续读缓存会把错误正文绑定到深链节点上。
      if (!canonicalPath) {
        throw new Error('文件位置已变化，无法确认读取的是同一节点，请在文件树中重新打开。')
      }
      node = { ...node, ...canonical, path: canonicalPath, isLeaf: true }
      read = await readSelectedNodeSource(node, workspaceId.value, raw, fileUrl, node.id,
        { networkOnly: true })
      if (isStale()) return { opened: false }
      if (read.nodeIdMismatch) {
        throw new Error('文件位置已变化，无法确认读取的是同一节点，请在文件树中重新打开。')
      }
    }
    const recovered = props.desktopInstance && desktopIpcAvailable() && isTextNodeKind(node.kind) &&
      !options.discardDraft ? await recoverDesktopEdit(workspaceId.value, node.id) : null
    if (isStale()) return { opened: false }
    const { etag, source: textSource, previewOnly } = read
    selected.value = { ...node, previewOnly }
    pendingSelection.value = null
    activeThreadId.value = null
    openThreadCount.value = 0
    fileIndex.value = null; indexError.value = ''; indexRequestVersion++
    fileTag.value = etag
    source.value = textSource
    savedSource.value = source.value
    if (recovered && recovered.content !== textSource) {
      source.value = recovered.content
      fileTag.value = recovered.etag
      message.value = '已恢复尚未保存的编辑。'
    } else if (recovered) {
      void persistEditor({ instanceId: props.desktopInstance!, workspaceId: workspaceId.value,
        nodeId: node.id, buffer: null })
    }
    if (isTextNodeKind(node.kind)) {
      lastTextPath.value = node.path
    }
    const validPanels = ['preview', 'source', 'split', 'history']
    const keepRoutePanel = !previewOnly && options.preservePanel
      && typeof route.query.panel === 'string'
      && validPanels.includes(route.query.panel)
    if (!keepRoutePanel) currentPanel.value = 'preview'
    void refreshCurrentRevisionBadge(node)
    if (isTextNodeKind(node.kind)) {
      void refreshIndex()
      if (!isDesktopShell()) void refreshDiscussionHighlights()
    }
    // 最后一次 await 之后仍要确认代次：被 B 取代的 A 不得再写 URL。
    if (isStale()) return { opened: false }
    await syncFileRoute(node, isStale)
    return { opened: true, path: node.path }
  } catch (cause) { if (!isStale()) error.value = errorText(cause); return { opened: false } }
  finally { busy.value = false }
}
async function selectCreatedFile(response: Response, path: string, parentId: string): Promise<OpenNodeOutcome> {
  refreshTree({ revealId: parentId })
  try {
    const { id } = await response.json() as { id: string }
    const detail = await api<Omit<FileNode, 'path' | 'isLeaf'>>(
      `/v1/workspaces/${workspaceId.value}/files/nodes/${id}`)
    return await loadSelected({ ...detail, path, isLeaf: true })
  } catch {
    error.value = '文件已保存，但未能自动打开。请在文件树中打开。'
    return { opened: false }
  }
}

async function refreshIndex() {
  const node = selected.value
  if (!node || !isTextNodeKind(node.kind)) return
  const version = ++indexRequestVersion
  const currentWorkspace = workspaceId.value
  indexError.value = ''
  try {
    const result = await api<FileIndex>(`/v1/workspaces/${currentWorkspace}/index/${node.path.split('/').map(encodeURIComponent).join('/')}`)
    if (version === indexRequestVersion && currentWorkspace === workspaceId.value && selected.value?.id === node.id)
      fileIndex.value = result
  } catch {
    if (version === indexRequestVersion) indexError.value = '无法读取索引状态。'
  }
}

async function saveSource() {
  if (!selected.value || !fileIsText.value || !canWrite.value || busy.value || viewedRevision.value) return
  const node = selected.value
  const generation = workspaceGeneration
  const draft = source.value
  const isCurrent = () => generation === workspaceGeneration && selected.value?.id === node.id
  clearFeedback()
  busy.value = true
  try {
    const response = await raw(fileUrl(workspaceId.value, selected.value.path), {
      method: 'PUT', body: draft,
      headers: { 'Content-Type': selected.value.kind === 1 ? 'text/markdown' : 'text/html', 'If-Match': fileTag.value }
    })
    if (!isCurrent()) return
    if (response.status === 412) {
      error.value = '保存冲突：服务器上已有新版本。你的修改仍保留在编辑器中，可对比差异后决定保留或覆盖。'
      void openSaveConflictDialog(response.headers.get('X-Cairn-Conflict-Id'))
      return
    }
    if (!response.ok) throw new Error(`保存失败（${response.status}）`)
    fileTag.value = response.headers.get('ETag') ?? fileTag.value
    savedSource.value = draft
    fileIndex.value = null
    await refreshIndex()
    if (!isCurrent()) return
    void refreshCurrentRevisionBadge(node)
    message.value = consumeLocalWrite()
      ? '已保存到本机，联网后会自动同步。'
      : '已保存。预览和索引将使用新版本。'
    // 新 revision 让批注重锚：面板按 revision 变化自动重载，高亮层随 iframe 重新 load 重建。
    void discussionPanel.value?.load()
    void refreshDiscussionHighlights()
    if (shell) void refreshDesktopSync()
  } catch (cause) { if (isCurrent()) error.value = errorText(cause) }
  finally { busy.value = false }
}

async function reloadSource() {
  if (!selected.value) return
  if (dirty.value && !await confirmAction('重新载入会丢失编辑器中未保存的内容，确定继续吗？', '重新载入')) return
  await loadSelected(selected.value, { discardDraft: true })
}

function parentLocation() {
  if (selected.value && canHaveChildNodes(selected.value.kind)) return { id: selected.value.id, path: selected.value.path }
  return { id: selected.value?.parentId ?? rootId.value,
    path: selected.value?.path.split('/').slice(0, -1).join('/') ?? '' }
}

function actionParentLocation() {
  return actionParent.value
    ? { id: actionParent.value.id, path: actionParent.value.path }
    : parentLocation()
}

function openCreate(type: 'markdown' | 'html', parent: FileNode | null = null) {
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  createType.value = type; createName.value = ''; createOpen.value = true; clearFeedback()
}

async function createResource() {
  if (!createName.value.trim() || !canWrite.value) return
  if (dirty.value && !await confirmAction('当前修改尚未保存。新建后将切换到新文档，确定继续吗？', '新建文档')) return
  busy.value = true; clearFeedback()
  try {
    const parent = actionParentLocation()
    const extension = createType.value === 'markdown' ? '.md' : '.html'
    const name = createName.value.trim().endsWith(extension) ? createName.value.trim() : createName.value.trim() + extension
    const path = parent.path ? `${parent.path}/${name}` : name
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': createType.value === 'markdown' ? 'text/markdown' : 'text/html', 'If-None-Match': '*' },
      body: createType.value === 'markdown' ? `# ${name.slice(0, -3)}\n` : `<!doctype html><html lang="zh-CN"><body><h1>${name.replace(/[<>&]/g, '')}</h1></body></html>`
    })
    if (!response.ok) throw new Error(`创建文件失败（${response.status}）`)
    createOpen.value = false
    actionParent.value = null
    if ((await selectCreatedFile(response, path, parent.id)).opened) message.value = '已创建并打开。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}


function assetContentType(name: string): string {
  const ext = name.toLowerCase().split('.').pop()
  switch (ext) {
    case 'md': return 'text/markdown'
    case 'html': return 'text/html'
    case 'png': return 'image/png'
    case 'jpg': case 'jpeg': return 'image/jpeg'
    case 'gif': return 'image/gif'
    case 'webp': return 'image/webp'
    case 'pdf': return 'application/pdf'
    case 'pptx': return 'application/vnd.openxmlformats-officedocument.presentationml.presentation'
    case 'mp4': return 'video/mp4'
    case 'mp3': return 'audio/mpeg'
    case 'm4a': return 'audio/mp4'
    default: return 'application/octet-stream'
  }
}

async function uploadAsset(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canWrite.value) { input.value = ''; actionParent.value = null; return }
  const viewable = /\.(md|html|png|jpe?g|gif|webp|pdf|mp4|mp3|m4a)$/i.test(file.name)
  const isText = /\.(md|html)$/i.test(file.name)
  const limit = viewable ? (isText ? 2 * 1024 * 1024 : 10 * 1024 * 1024) : 100 * 1024 * 1024
  if (file.size > limit) {
    error.value = '单个附件不超过 100 MiB；可查看文件不超过 10 MiB（文本 2 MiB）。'
    input.value = ''; actionParent.value = null; return
  }
  if (dirty.value && !await confirmAction('当前修改尚未保存。上传后将切换文件，确定继续吗？', '上传文件')) {
    input.value = ''; actionParent.value = null; return
  }
  const parent = actionParentLocation()
  const path = parent.path ? `${parent.path}/${file.name}` : file.name
  busy.value = true; clearFeedback()
  try {
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT',
      headers: { 'Content-Type': assetContentType(file.name), 'If-None-Match': '*' },
      body: file
    })
    if (response.status === 413) throw new Error('文件超过大小上限。')
    if (response.status === 422) throw new Error('不支持的文件格式或文件名，请核对扩展名与文件内容。')
    if (response.status === 409 || response.status === 428) throw new Error('同一目录已有同名文件，请先改名。')
    if (!response.ok) throw new Error(`文件上传失败（${response.status}）`)
    refreshTree()
    message.value = viewable ? '文件已上传。' : '附件已上传（仅可下载，不提供在线查看）。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false; input.value = ''; actionParent.value = null }
}

function beginAssetUpload(parent: FileNode | null = null) {
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  assetInput.value?.click()
}

async function uploadImage(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canWrite.value) { input.value = ''; actionParent.value = null; return }
  const replacing = replacingImage.value && selected.value?.kind === 3
  const parent = actionParentLocation()
  const path = replacing ? selected.value!.path : parent.path ? `${parent.path}/${file.name}` : file.name
  if (dirty.value && !await confirmAction('当前修改尚未保存。上传后将切换到新图片，确定继续吗？', '上传图片')) {
    input.value = ''; actionParent.value = null; return
  }
  busy.value = true; clearFeedback()
  try {
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': file.type, [replacing ? 'If-Match' : 'If-None-Match']: replacing ? fileTag.value : '*' },
      body: file
    })
    if (response.status === 412) throw new Error('图片已有新版本，请重新载入后再替换。')
    if (!response.ok) throw new Error(`图片上传失败（${response.status}）`)
    if (replacing) {
      refreshTree()
      fileTag.value = response.headers.get('ETag') ?? fileTag.value
      void refreshCurrentRevisionBadge(selected.value)
      message.value = '图片已上传。'
    } else if ((await selectCreatedFile(response, path, parent.id)).opened) message.value = '图片已上传并打开。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false; input.value = ''; replacingImage.value = false; actionParent.value = null }
}

async function uploadText(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canWrite.value) { input.value = ''; actionParent.value = null; return }
  busy.value = true; clearFeedback()
  try {
    const extension = file.name.toLowerCase().endsWith('.md') ? '.md'
      : file.name.toLowerCase().endsWith('.html') ? '.html' : null
    if (!extension) throw new Error('请选择 Markdown 或 HTML 文件。')
    if (file.size > 2 * 1024 * 1024) throw new Error('文本文件不能超过 2 MB。')
    if (dirty.value && !await confirmAction('当前修改尚未保存。上传后将切换到新文档，确定继续吗？', '上传文档')) return
    const parent = actionParentLocation()
    const path = parent.path ? `${parent.path}/${file.name}` : file.name
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': extension === '.md' ? 'text/markdown' : 'text/html', 'If-None-Match': '*' },
      body: file
    })
    if (response.status === 409 || response.status === 428) throw new Error('同一目录已有同名文件。请先改名，或打开已有文件编辑。')
    if (!response.ok) throw new Error(`文本文件上传失败（${response.status}）。请确认文件为 UTF-8 编码。`)
    if ((await selectCreatedFile(response, path, parent.id)).opened) message.value = '文档已上传并打开。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false; input.value = ''; actionParent.value = null }
}

function beginTextUpload(parent: FileNode | null = null) {
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  textInput.value?.click()
}

function beginImageUpload(replace: boolean, parent: FileNode | null = null) {
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  replacingImage.value = replace
  imageInput.value?.click()
}

function relativeImagePath(documentPath: string, imagePath: string) {
  const from = documentPath.split('/').slice(0, -1)
  const to = imagePath.split('/')
  while (from.length && to.length && from[0].toLocaleLowerCase() === to[0].toLocaleLowerCase()) {
    from.shift(); to.shift()
  }
  return [...from.map(() => '..'), ...to].map(part => part === '..' ? part : encodeURIComponent(part)).join('/')
}

async function copyImagePath() {
  if (!selected.value || selected.value.kind !== 3) return
  try {
    const path = lastTextPath.value ? relativeImagePath(lastTextPath.value, selected.value.path) : selected.value.path
    await navigator.clipboard.writeText(path)
    message.value = lastTextPath.value ? `已复制相对于 ${lastTextPath.value} 的图片路径。` : '已复制空间内图片路径。'
  } catch { error.value = '无法写入剪贴板，请手动复制文件路径。' }
}

function collapseFileSidebar() {
  fileSidebarCollapsed.value = true
  workspaceMenuOpen.value = false
  contextMenu.value = null
  resourceMenu.value?.removeAttribute('open')
}

function toggleFileSidebar() {
  if (fileSidebarCollapsed.value) {
    fileSidebarCollapsed.value = false
  } else {
    collapseFileSidebar()
  }
}

function previewScrollElement(): Element | null {
  try {
    const doc = previewFrame.value?.contentDocument
    return doc?.scrollingElement ?? doc?.documentElement ?? doc?.body ?? null
  } catch { return null }
}

function syncScroll(origin: 'source' | 'preview', ratio: number) {
  if (currentPanel.value !== 'split') return
  scrollSync.onScroll(origin, ratio)
}

function onPreviewScroll() {
  const scroller = previewScrollElement()
  if (!scroller) return
  syncScroll('preview', elementScrollRatio(scroller))
}

watch(currentPanel, async (next, prev) => {
  if (next !== 'split') return
  await nextTick()
  if (prev === 'preview') {
    scrollSync.syncNow('preview', elementScrollRatio(previewScrollElement()))
  } else if (prev === 'source') {
    scrollSync.syncNow('source', sourceEditor.value?.getScrollRatio() ?? 0)
  }
})

async function onPreviewLoad(event: Event) {
  previewScrollWindow?.removeEventListener('scroll', onPreviewScroll)
  previewScrollDocument?.removeEventListener('scroll', onPreviewScroll)
  const frame = event.target as HTMLIFrameElement
  previewScrollWindow = frame.contentWindow
  previewScrollDocument = frame.contentDocument
  if (previewScrollDocument) previewScrollDocument.addEventListener('scroll', onPreviewScroll, { passive: true })
  else previewScrollWindow?.addEventListener('scroll', onPreviewScroll, { passive: true })
  await applyPreviewEnhancements(frame, {
    isMarkdown: selected.value?.kind === 1,
    onOpenContent: payload => { contentViewer.value = payload }
  })
  attachDiscussion(frame)
  if (currentPanel.value === 'split') {
    const ratio = sourceEditor.value?.getScrollRatio() ?? 0
    if (ratio > 0) scrollSync.syncNow('source', ratio)
  }
}

function clearHoverTimer(): void {
  if (hoverHideTimer !== undefined) {
    window.clearTimeout(hoverHideTimer)
    hoverHideTimer = undefined
  }
}

function cancelHoverHide(): void {
  clearHoverTimer()
}

function scheduleHoverHide(): void {
  clearHoverTimer()
  hoverHideTimer = window.setTimeout(() => {
    hoveredThread.value = null
  }, 180)
}

function clearFloatingPopovers(): void {
  clearHoverTimer()
  hoveredThread.value = null
  commentPopoverMode.value = 'hidden'
  floatingSelection.value = null
  floatingError.value = ''
}

function startInlineComment(): void {
  if (!floatingSelection.value || discussionOffline.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  clearHoverTimer()
  hoveredThread.value = null
  floatingError.value = ''
  commentPopoverMode.value = 'compose'
}

function cancelInlineComment(): void {
  commentPopoverMode.value = 'hidden'
  floatingSelection.value = null
  floatingError.value = ''
}

function openThreadFromHover(threadId: string): void {
  clearHoverTimer()
  hoveredThread.value = null
  cancelInlineComment()
  activeThreadId.value = threadId
  showDiscussion.value = true
}

function annotateMobileSelection(): void {
  if (!floatingSelection.value || discussionOffline.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  pendingSelection.value = {
    quote: floatingSelection.value.quote,
    anchor: floatingSelection.value.anchor,
  }
  cancelInlineComment()
  showDiscussion.value = true
}

async function submitInlineComment(body: string): Promise<void> {
  if (!floatingSelection.value || !selected.value || !discussionRevision.value || floatingBusy.value) return
  floatingBusy.value = true
  floatingError.value = ''
  try {
    await createDiscussion(
      workspaceId.value,
      selected.value.id,
      discussionRevision.value,
      body,
      floatingSelection.value.anchor,
    )
    cancelInlineComment()
    pendingSelection.value = null
    previewFrame.value?.contentDocument?.getSelection?.()?.removeAllRanges()
    await refreshDiscussionHighlights()
    if (showDiscussion.value) {
      await discussionPanel.value?.load()
    }
  } catch (cause) {
    floatingError.value = errorText(cause, '发表评论失败，请重试。')
  } finally {
    floatingBusy.value = false
  }
}

/** 宿主侧批注层只在浏览器预览上挂载：桌面本地 srcdoc 本期不注入块标识（D7）。 */
function attachDiscussion(frame: HTMLIFrameElement) {
  annotationLayer?.detach()
  annotationLayer = null
  clearFloatingPopovers()
  if (isDesktopShell() || !frame.contentDocument || !discussionRevision.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  annotationLayer = attachAnnotationLayer(frame, {
    onSelection: (selection: AnnotationSelection) => {
      if (discussionPanel.value?.isReanchoring) {
        pendingSelection.value = { quote: selection.quote, anchor: selection.anchor }
        return
      }
      if (discussionOffline.value) return
      if (commentPopoverMode.value === 'compose') return
      clearHoverTimer()
      hoveredThread.value = null
      floatingError.value = ''
      floatingSelection.value = {
        quote: selection.quote,
        anchor: selection.anchor,
        rect: selection.rect,
      }
      commentPopoverMode.value = 'prompt'
    },
    onSelectionClear: () => {
      if (commentPopoverMode.value === 'prompt') {
        cancelInlineComment()
      }
    },
    onQuickComment: () => {
      if (commentPopoverMode.value === 'prompt') startInlineComment()
    },
    onHighlightHover: event => {
      if (isCompact.value || commentPopoverMode.value === 'compose') return
      if (event) {
        cancelHoverHide()
        hoveredThread.value = event
      } else {
        scheduleHoverHide()
      }
    },
    onHighlightClick: id => {
      openThreadFromHover(id)
    }
  })
  void refreshDiscussionHighlights()
}

async function refreshDiscussionHighlights(): Promise<void> {
  if (!selected.value || !discussionRevision.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    openThreadCount.value = 0
    annotationLayer?.setThreads([])
    return
  }
  try {
    const result = await listDiscussions(workspaceId.value, selected.value.id,
      discussionRevision.value, 'open')
    openThreadCount.value = result.items.length
    annotationLayer?.setThreads(result.items)
    if (pendingScrollThreadId.value) {
      annotationLayer?.scrollToThread(pendingScrollThreadId.value)
      pendingScrollThreadId.value = null
    }
  } catch { annotationLayer?.setThreads([]) }
}

async function removeNode(node: FileNode) {
  contextMenu.value = null
  if (!canWrite.value || !await confirmAction(`确定删除「${node.name}」及其子项吗？`, '删除资源', true)) return
  busy.value = true; clearFeedback()
  try {
    const response = await raw(`/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, {
      method: 'DELETE', headers: { 'If-Match': `"v${node.treeVersion}"` }
    })
    if (!response.ok) throw new Error(`删除失败（${response.status}），可能需要刷新文件树。`)
    if (selected.value?.id === node.id || selected.value?.path.startsWith(`${node.path}/`)) {
      selected.value = null; source.value = ''; savedSource.value = ''; fileTag.value = ''
      revisionBadgeVersion++; currentRevisionNumber.value = null
      historyOpen.value = false; clearHistoricalInspection()
    }
    refreshTree()
    message.value = '已移入待恢复状态。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}

function openRename(node: FileNode) {
  contextMenu.value = null
  renameTarget.value = node
  moveName.value = node.name
  moveOpen.value = true
  clearFeedback()
}

function openFileShare(node: FileNode) {
  contextMenu.value = null
  if (canShare.value) fileShareDialog.value?.show(node, workspaceId.value)
}

// ---------- 手机端外壳：底部栏目、返回与动作面板 ----------

async function openSearchDialog() {
  searchOpen.value = true
  await nextTick()
  const focusInput = () => document.getElementById('search-dialog-query')?.focus()
  focusInput()
  // ElDialog 内容在过渡后才完成挂载时再补一次焦点，不阻塞交互。
  window.setTimeout(focusInput, 60)
}

async function mobileNavigate(target: Area) {
  if (target === area.value) {
    // 再次点击当前栏目回到该栏目的导航根页。
    if (target === 'knowledge' && !showMobileTree.value) await mobileBack()
    if (target === 'sites' && siteId.value) await mobileBack()
    if (target === 'tasks' && route.path !== '/tasks') await queueNavigation(() => router.push({ name: 'tasks' }))
    return
  }
  await activateArea(target)
}

async function mobileBack() {
  if (area.value === 'sites') {
    clearSiteSelection()
    await queueNavigation(() => router.push({ name: 'sites', params: { siteId: '' } }))
    return
  }
  if (area.value !== 'knowledge') return
  if (dirty.value && !await confirmAction('当前修改尚未保存。返回文件树会丢失这些修改，确定继续吗？', '返回文件树')) return
  // 确认丢弃后必须先还原内存缓冲，否则 applyRoute 会因 dirty 仍为真而把用户弹回详情。
  if (dirty.value) source.value = savedSource.value
  previewFullscreen.value = false
  await queueNavigation(() => router.push({
    name: 'knowledge',
    params: { workspaceId: workspaceId.value }
  }))
}

function closeMobileSheet() {
  mobileSheet.value = null
  sheetNode.value = null
  moveTargetNode.value = null
  sheetSiblings.value = []
}

const canMoveSheetUp = computed(() =>
  !!sheetNode.value && computeSiblingReorderBeforeId(sheetSiblings.value, sheetNode.value.id, 'up').ok
)
const canMoveSheetDown = computed(() =>
  !!sheetNode.value && computeSiblingReorderBeforeId(sheetSiblings.value, sheetNode.value.id, 'down').ok
)

function openSheetNode(node: FileNode) {
  sheetNode.value = node
  mobileSheet.value = 'node'
  const treeNode = treeRef.value?.getNode(node.id)
  const loadedSiblings = treeNode?.parent?.childNodes?.map(item => ({ id: (item.data as FileNode).id })) ?? []
  sheetSiblings.value = loadedSiblings
  if (!loadedSiblings.length && workspaceId.value) {
    const query = node.parentId && node.parentId !== rootId.value
      ? `?parentId=${encodeURIComponent(node.parentId)}`
      : ''
    void api<{ nodes: { id: string }[] }>(`/v1/workspaces/${workspaceId.value}/files/tree${query}`)
      .then(result => {
        if (sheetNode.value?.id === node.id) {
          sheetSiblings.value = result.nodes.map(item => ({ id: item.id }))
        }
      })
      .catch(() => {})
  }
}

function runSheetMoveNode() {
  if (!sheetNode.value) return
  moveTargetNode.value = sheetNode.value
  sheetNode.value = null
  sheetSiblings.value = []
  mobileSheet.value = 'move'
}

function runSheetOpenNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void openNode(node)
}
function runSheetDownloadNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void downloadNode(node)
}
function runSheetShareNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openFileShare(node)
}
function runSheetCreateChild(type: 'markdown' | 'html') {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openCreate(type, node)
}
function runSheetUploadText() {
  const node = sheetNode.value
  closeMobileSheet()
  beginTextUpload(node)
}
function runSheetUploadImage() {
  const node = sheetNode.value
  closeMobileSheet()
  beginImageUpload(false, node)
}
function runSheetUploadAsset() {
  const node = sheetNode.value
  closeMobileSheet()
  beginAssetUpload(node)
}
function runSheetRenameNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openRename(node)
}
function runSheetRemoveNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void removeNode(node)
}

function runDocumentDownload() { closeMobileSheet(); void downloadSelected() }
function runDocumentShare() {
  const node = selected.value
  closeMobileSheet()
  if (node) openFileShare(node)
}
function runDocumentEditMetadata() { closeMobileSheet(); editMetadata() }
function runDocumentReplaceImage() { closeMobileSheet(); beginImageUpload(true) }
function runDocumentCopyImagePath() { closeMobileSheet(); void copyImagePath() }
function runDocumentReload() { closeMobileSheet(); void reloadSource() }
function runDocumentRename() {
  const node = selected.value
  closeMobileSheet()
  if (node) openRename(node)
}
function runDocumentRemove() {
  const node = selected.value
  closeMobileSheet()
  if (node) void removeNode(node)
}
function runDocumentFullscreen() {
  closeMobileSheet()
  previewFullscreen.value = true
  currentPanel.value = 'preview'
}
function runDocumentHistory() {
  closeMobileSheet()
  openHistory()
}
function runDocumentToggleTheme() {
  closeMobileSheet()
  previewTheme.value = previewTheme.value === 'dark' ? 'light' : 'dark'
}
function runDocumentDiscussion() {
  closeMobileSheet()
  showDiscussion.value = true
}
function runDocumentSearchTag(tag: string) {
  closeMobileSheet()
  searchByTag(tag)
}
function runMobileEditorAction(action: EditorToolbarAction) {
  const editor = sourceEditor.value
  if (!editor || !selected.value) return
  const isHtml = selected.value.kind === 2
  switch (action) {
    case 'h2':
      if (isHtml) editor.wrapSelection('<h2>', '</h2>', '标题')
      else editor.insertLinePrefix('## ')
      break
    case 'bold':
      editor.wrapSelection(isHtml ? '<strong>' : '**', isHtml ? '</strong>' : '**', '加粗文本')
      break
    case 'italic':
      editor.wrapSelection('*', '*', '斜体文本')
      break
    case 'code':
      editor.wrapSelection(isHtml ? '<code>' : '`', isHtml ? '</code>' : '`', 'code')
      break
    case 'list':
      editor.insertLinePrefix('- ')
      break
    case 'link':
      editor.insertLink()
      break
    case 'math':
      editor.insertMath()
      break
    case 'undo':
      editor.undo()
      break
    case 'redo':
      editor.redo()
      break
  }
}

function revokeViewedImageUrl() {
  if (viewedImageUrl.value) URL.revokeObjectURL(viewedImageUrl.value)
  viewedImageUrl.value = ''
}

function clearHistoricalInspection() {
  inspectVersion++
  viewedRevision.value = null
  viewedRevisionText.value = ''
  revokeViewedImageUrl()
}

function exitHistoricalInspection() {
  clearHistoricalInspection()
  if (shell && fileIsText.value) void refreshPreviewImages()
}

async function jumpToCurrentWithThread(threadId?: string) {
  exitHistoricalInspection()
  if (threadId) {
    activeThreadId.value = threadId
    showDiscussion.value = true
  }
  await nextTick()
  await refreshDiscussionHighlights()
}

async function refreshCurrentRevisionBadge(node: FileNode | null) {
  const seq = ++revisionBadgeVersion
  if (!node || node.kind === 0 || historyOffline.value) {
    currentRevisionNumber.value = null
    return
  }
  const ws = workspaceId.value
  if (!ws) return
  try {
    const res = await listRevisions(ws, node.id, { limit: 1 })
    if (seq !== revisionBadgeVersion || workspaceId.value !== ws || selected.value?.id !== node.id) return
    currentRevisionNumber.value = res.currentRevisionNumber
  } catch {
    if (seq === revisionBadgeVersion) currentRevisionNumber.value = null
  }
}

function syncHistoryStateFromRoute() {
  if (!selected.value || selected.value.kind === 0) {
    historyOpen.value = false
    return
  }
  const revId = typeof route.query.rev === 'string' && route.query.rev ? route.query.rev : null
  const compareId = typeof route.query.compare === 'string' && route.query.compare ? route.query.compare : null
  historyInitialRevId.value = revId
  historyInitialCompareId.value = compareId
  historyOpen.value = route.query.panel === 'history'
}

async function syncHistoryQuery(open: boolean, revId?: string | null, compareId?: string | null) {
  await queueNavigation(() => {
    const query = currentQuery()
    if (open) {
      query.panel = 'history'
      if (revId) query.rev = revId
      else delete query.rev
      if (compareId) query.compare = compareId
      else delete query.compare
    } else {
      delete query.rev
      delete query.compare
      if (query.panel === 'history') query.panel = 'preview'
    }
    return router.replace({ query })
  })
}

function openHistory(revId?: string | null, compareId?: string | null) {
  if (!selected.value || selected.value.kind === 0) return
  if (revId !== undefined) historyInitialRevId.value = revId
  if (compareId !== undefined) historyInitialCompareId.value = compareId
  historyOpen.value = true
  void syncHistoryQuery(true, historyInitialRevId.value, historyInitialCompareId.value)
}

function closeHistory() {
  historyOpen.value = false
  void syncHistoryQuery(false)
}

function onHistorySelectionChange(payload: { revId: string | null; compareId: string | null }) {
  historyInitialRevId.value = payload.revId
  historyInitialCompareId.value = payload.compareId
  if (historyOpen.value) {
    void syncHistoryQuery(true, payload.revId, payload.compareId)
  }
}

async function inspectRevision(rev: RevisionItem | null) {
  if (!rev || rev.isCurrent || !selected.value) {
    exitHistoricalInspection()
    historyOpen.value = false
    void syncHistoryQuery(false)
    return
  }
  const node = selected.value
  const ws = workspaceId.value
  const seq = ++inspectVersion
  clearFeedback()
  clearFloatingPopovers()
  pendingSelection.value = null
  historyOpen.value = false
  void syncHistoryQuery(false)
  viewedRevision.value = rev
  viewedRevisionText.value = ''
  revokeViewedImageUrl()

  try {
    if (isTextNodeKind(node.kind)) {
      const text = historyOffline.value && desktopIpcAvailable()
        ? await readCachedRevisionText(ws, rev.id)
        : await readRevisionText(ws, rev.id)
      if (seq !== inspectVersion || selected.value?.id !== node.id) return
      viewedRevisionText.value = text
      if (shell) void refreshPreviewImages()
    } else if (node.kind === 3) {
      const url = await readRevisionBlobUrl(ws, rev.id)
      if (seq !== inspectVersion || selected.value?.id !== node.id) {
        URL.revokeObjectURL(url)
        return
      }
      viewedImageUrl.value = url
    }
  } catch (cause) {
    if (seq !== inspectVersion) return
    error.value = errorText(cause)
  }
}

async function restoreViewedRevision() {
  const node = selected.value
  const rev = viewedRevision.value
  if (!node || !rev || !canWrite.value || busy.value || historyOffline.value) return
  const warning = dirty.value
    ? '编辑器中仍有未保存的本地修改，恢复历史版本会刷新当前文档内容。确定继续恢复吗？'
    : `确定将「${node.name}」恢复到历史版本 v${rev.revisionNumber} 吗？系统将基于该快照创建一条新的当前版本，历史记录不会丢失。`
  if (!await confirmAction(warning, '恢复至此版本', dirty.value, '确认恢复')) return

  busy.value = true
  clearFeedback()
  try {
    const latestTag = fileTag.value || `"${rev.id.replaceAll('-', '')}"`
    const result = await restoreRevision(workspaceId.value, node.id, rev.id, latestTag)
    await onHistoryRestored(result)
  } catch (cause) {
    if (cause instanceof RevisionActionError && cause.status === 412) {
      error.value = cause.message
    } else {
      error.value = errorText(cause)
    }
  } finally {
    busy.value = false
  }
}

async function duplicateViewedRevision() {
  const node = selected.value
  const rev = viewedRevision.value
  if (!node || !rev || !canWrite.value || busy.value || historyOffline.value) return
  const name = await promptName('另存历史版本为副本', defaultDuplicateName(node.name, rev.revisionNumber))
  if (!name) return
  busy.value = true
  clearFeedback()
  try {
    const result = await duplicateRevision(workspaceId.value, node.id, rev.id, { name })
    onHistoryDuplicated(result)
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    busy.value = false
  }
}

async function downloadRevision(rev: RevisionItem) {
  const node = selected.value
  if (!node) return
  const path = revisionContentUrl(workspaceId.value, rev.id, true)
  const dot = node.name.lastIndexOf('.')
  const name = dot > 0
    ? `${node.name.slice(0, dot)} (v${rev.revisionNumber})${node.name.slice(dot)}`
    : `${node.name} (v${rev.revisionNumber})`
  try {
    if (shell) return await downloadDesktopAsset(path, name)
    const response = await raw(path)
    if (!response.ok) throw new Error(`下载失败（${response.status}）。`)
    const url = URL.createObjectURL(await response.blob())
    const link = document.createElement('a')
    link.href = url
    link.download = name
    document.body.append(link)
    link.click()
    link.remove()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) {
    error.value = errorText(cause)
  }
}

async function onHistoryRestored(result: RestoreRevisionResponse) {
  const node = selected.value
  clearHistoricalInspection()
  if (node && node.id === result.nodeId) {
    await loadSelected(node)
    void discussionPanel.value?.load()
    void refreshDiscussionHighlights()
  }
  message.value = result.alreadyCurrent
    ? `当前版本内容已与所选版本一致（v${result.revisionNumber}）。`
    : `已恢复至新版本 v${result.revisionNumber}。`
}

function onHistoryDuplicated(result: DuplicateRevisionResponse) {
  refreshTree({ revealId: result.parentId ?? undefined })
  message.value = `已另存为副本「${result.name}」（v${result.revisionNumber}）。`
}

function closeSaveConflictDialog() {
  saveConflictReadVersion++
  saveConflictOpen.value = false
  saveConflictLoading.value = false
  saveConflictTarget.value = null
}

function sameConflictNode(actual: string | null, expected: string) {
  return actual?.trim().toLowerCase() === expected.trim().toLowerCase()
}

async function openSaveConflictDialog(conflictId: string | null) {
  const node = selected.value
  if (!node) return
  const workspace = workspaceId.value
  const generation = workspaceGeneration
  const version = ++saveConflictReadVersion
  const isCurrent = () => version === saveConflictReadVersion && generation === workspaceGeneration
    && selected.value?.id === node.id
  saveConflictOpen.value = true
  saveConflictLoading.value = true
  saveConflictError.value = ''
  saveConflictTarget.value = null
  const identityError = '无法确认服务器上的同一文档。你的修改仍保留在编辑器中。'
  try {
    const metadata = await raw(`/v1/workspaces/${workspace}/files/nodes/${node.id}`, { networkOnly: shell })
    if (!metadata.ok) throw new Error(`${identityError}（${metadata.status}）`)
    const canonical = await metadata.json() as NodeDetail
    if (!sameConflictNode(canonical.id ?? null, node.id)) throw new Error(identityError)
    const path = canonical.path ?? await resolveNodePath(workspace, node.id, { authoritative: true, networkOnly: shell })
    if (!isCurrent()) return
    if (!path) throw new Error(identityError)
    const latest = await raw(fileUrl(workspace, path), { networkOnly: shell })
    if (!isCurrent()) return
    if (!latest.ok) throw new Error(`${identityError}（${latest.status}）`)
    const etag = latest.headers.get('ETag')
    if (!etag || !sameConflictNode(latest.headers.get('X-Cairn-Node-Id'), node.id)) throw new Error(identityError)
    const content = await latest.text()
    if (!isCurrent()) return
    saveConflictTarget.value = { workspaceId: workspace, node: { ...node, ...canonical, id: node.id, path },
      conflictId, content, etag }
  } catch (cause) {
    if (isCurrent()) saveConflictError.value = errorText(cause)
  } finally {
    if (isCurrent()) saveConflictLoading.value = false
  }
}

async function reloadFromConflictDialog() {
  await resolveSaveConflict(false)
}

async function overwriteFromConflictDialog() {
  await resolveSaveConflict(true)
}

async function resolveSaveConflict(overwrite: boolean) {
  const target = saveConflictTarget.value
  if (!target || !saveConflictOpen.value || saveConflictBusy.value || !fileIsText.value
    || (overwrite && !canWrite.value)) return
  const { workspaceId: workspace, node, conflictId, etag } = target
  const generation = workspaceGeneration
  const isCurrent = () => generation === workspaceGeneration && workspace === workspaceId.value
    && selected.value?.id === node.id
  if (!isCurrent()) return
  const draft = source.value
  saveConflictBusy.value = true
  saveConflictError.value = ''
  try {
    let acceptedTag = etag
    let content = target.content
    let response: Response | undefined
    if (shell) {
      await flushEditorBuffers()
      if (!isCurrent()) return
      response = await resolveDesktopSaveConflict({ workspaceId: workspace, nodeId: node.id,
        conflictId, path: node.path, etag }, draft, overwrite)
    } else if (overwrite) {
      response = await raw(fileUrl(workspace, node.path), {
        method: 'PUT', body: draft,
        headers: {
          'Content-Type': node.kind === 1 ? 'text/markdown' : 'text/html',
          'If-Match': etag,
          'X-Cairn-Node-Id': node.id,
        },
      })
    }
    if (!isCurrent()) return
    if (response) {
      if (response.status === 412) {
        await openSaveConflictDialog(conflictId)
        if (isCurrent() && saveConflictTarget.value) saveConflictError.value = '服务器刚刚再次更新，请确认最新差异后再提交。'
        return
      }
      if (!response.ok) throw new Error(`处理保存冲突失败（${response.status}）`)
      const tag = response.headers.get('ETag')
      if (!tag || !sameConflictNode(response.headers.get('X-Cairn-Node-Id'), node.id)) {
        throw new Error('无法确认保存结果属于同一文档。你的修改仍保留在编辑器中。')
      }
      acceptedTag = tag
      content = shell ? await response.text() : draft
    }
    if (!isCurrent()) return
    const moved = selected.value?.path !== node.path || selected.value?.parentId !== node.parentId
    fileTag.value = acceptedTag
    savedSource.value = content
    if (source.value === draft) source.value = content
    selected.value = node
    lastTextPath.value = node.path
    closeSaveConflictDialog()
    error.value = ''
    message.value = overwrite ? '已覆盖保存为最新版本。' : '已使用服务器最新版本覆盖本地编辑器内容。'
    if (moved) {
      loadedNodePaths.set(node.id, node.path)
      refreshTree({ revealId: node.parentId ?? undefined })
      void restoreFileRoute(() => !isCurrent())
    }
    fileIndex.value = null
    void refreshIndex()
    void refreshCurrentRevisionBadge(node)
    void discussionPanel.value?.load()
    void refreshDiscussionHighlights()
    if (shell) void refreshDesktopSync()
  } catch (cause) {
    if (isCurrent()) {
      saveConflictTarget.value = null
      saveConflictError.value = errorText(cause)
    }
  } finally {
    saveConflictBusy.value = false
  }
}
function runSiteManage() { closeMobileSheet(); siteManager.value?.openFor(siteId.value) }
function runSiteOpen() { closeMobileSheet(); void openSite() }
function runSiteRefresh() { closeMobileSheet(); void loadSitePreview() }
function runAccountLogout() { closeMobileSheet(); void logout() }

async function downloadNode(node: FileNode) {
  if (node.kind === 0) return
  try {
    const path = fileUrl(workspaceId.value, node.path)
    if (shell) return await downloadDesktopAsset(path, node.name)
    const response = await raw(path)
    if (!response.ok) throw new Error(`下载失败（${response.status}）。`)
    const url = URL.createObjectURL(await response.blob())
    const link = document.createElement('a')
    link.href = url
    link.download = node.name
    document.body.append(link)
    link.click()
    link.remove()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) { error.value = errorText(cause) }
}

async function downloadSelected() {
  const node = selected.value
  if (!node || node.kind === 0) return
  await downloadNode(node)
}

async function renameNode() {
  if (!renameTarget.value || !canWrite.value) return
  const node = renameTarget.value
  busy.value = true; clearFeedback()
  try {
    const name = moveName.value.trim()
    if (!name) throw new Error('请输入名称。')
    if (name === node.name) { moveOpen.value = false; return }
    const response = await raw(`/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, {
      method: 'PATCH', headers: { 'Content-Type': 'application/json', 'If-Match': `"v${node.treeVersion}"` },
      body: JSON.stringify({ parentId: node.parentId, name })
    })
    if (response.status === 412) throw new Error('文件树已有新版本，请刷新后重试。')
    if (!response.ok) throw new Error(`重命名失败（${response.status}）。`)
    const result = await response.json() as { treeVersion: number; referencesMayBreak: boolean }
    if (selected.value?.id === node.id) selected.value = { ...node, name,
      path: [...node.path.split('/').slice(0, -1), name].join('/'), treeVersion: result.treeVersion }
    else if (selected.value?.path.startsWith(`${node.path}/`)) selected.value = null
    refreshTree()
    moveOpen.value = false
    message.value = result.referencesMayBreak
      ? '已重命名。请检查文档中的相对图片与文件链接。' : '已更新。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}

function canCreateFromDocument(node: FileNode | null) {
  return !!workspace.value && !!node && node.kind !== 0
}
function createFromDocument(node: FileNode | null) {
  if (!node || !canCreateFromDocument(node)) return
  contextMenu.value = null
  closeMobileSheet()
  taskDocument.value = { workspaceId: workspaceId.value, nodeId: node.id, name: node.name }
}
function taskSavedFromDocument() {
  taskDocument.value = null
  message.value = '已创建任务并关联当前文档。'
}
function openTreeMenu(event: Event, node: FileNode) {
  event.preventDefault()
  if (!canWrite.value && !canCreateFromDocument(node)) return
  const pointer = event as MouseEvent
  openTreeMenuAt(node, pointer.clientX, pointer.clientY)
}

let treeTouchTimer: ReturnType<typeof setTimeout> | undefined
function startTreeTouch(event: TouchEvent, node: FileNode) {
  clearTimeout(treeTouchTimer)
  const touch = event.touches[0]
  if (!touch || (!canWrite.value && !canCreateFromDocument(node))) return
  const { clientX, clientY } = touch
  treeTouchTimer = setTimeout(() => openTreeMenuAt(node, clientX, clientY), 550)
}
function cancelTreeTouch() { clearTimeout(treeTouchTimer) }
function openTreeMenuAt(node: FileNode, x: number, y: number) {
  resourceMenu.value?.removeAttribute('open')
  const menuHeight = canHaveChildNodes(node.kind) ? 335 : 150
  contextMenuReturnFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
  contextMenu.value = { x: Math.max(0, Math.min(x, window.innerWidth - 208)),
    y: Math.max(0, Math.min(y, window.innerHeight - menuHeight)), node }
  void nextTick(() => treeMenuItemElements()[0]?.focus())
}
function treeMenuItemElements(): HTMLElement[] {
  return Array.from(contextMenuElement.value?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])
}
function closeTreeMenu(restoreFocus = true) {
  contextMenu.value = null
  if (restoreFocus) contextMenuReturnFocus?.focus()
  contextMenuReturnFocus = null
}
function onTreeMenuKeydown(event: KeyboardEvent) {
  const items = treeMenuItemElements()
  if (!items.length) return
  const index = items.findIndex(item => item === document.activeElement)
  if (event.key === 'Escape') {
    event.preventDefault(); event.stopPropagation()
    closeTreeMenu()
    return
  }
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    event.preventDefault()
    const delta = event.key === 'ArrowDown' ? 1 : -1
    const next = index < 0
      ? (delta > 0 ? 0 : items.length - 1)
      : (index + delta + items.length) % items.length
    items[next]?.focus()
    return
  }
  if (event.key === 'Home' || event.key === 'End') {
    event.preventDefault()
    items[event.key === 'Home' ? 0 : items.length - 1]?.focus()
  }
}
function openTreeKeyboardMenu(event: KeyboardEvent, node: FileNode) {
  if (event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return
  event.preventDefault()
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect()
  if (canWrite.value || canCreateFromDocument(node)) openTreeMenuAt(node, bounds.right, bounds.bottom)
}

function allowTreeDrag(node: TreeNode) { return !isCompact.value && canWrite.value && !busy.value && !dirty.value && node.level > 0 }
function allowTreeDrop(_dragging: TreeNode, target: TreeNode, type: 'inner' | 'prev' | 'next') {
  return type === 'inner' ? canHaveChildNodes((target.data as FileNode).kind) : target.level > 0
}

async function applyMovedNodeResult(
  node: FileNode,
  parentId: string,
  parentPath: string,
  result: { treeVersion: number; referencesMayBreak: boolean },
) {
  if (selected.value?.id === node.id) {
    selected.value = {
      ...selected.value,
      parentId,
      path: parentPath ? `${parentPath}/${node.name}` : node.name,
      treeVersion: result.treeVersion,
    }
    await restoreFileRoute()
  } else if (selected.value?.path.startsWith(`${node.path}/`)) {
    selected.value = null
  }
  message.value = result.referencesMayBreak
    ? '位置已更新。请检查文档中的相对图片与文件链接。' : '顺序已更新。'
}

async function performNodeMove(node: FileNode, parentId: string, parentPath: string, beforeId: string | null) {
  if (!canWrite.value || busy.value) return
  busy.value = true
  clearFeedback()
  try {
    const result = await moveNodePosition({
      fetcher: raw,
      workspaceId: workspaceId.value,
      node,
      parentId,
      beforeId,
    })
    await applyMovedNodeResult(node, parentId, parentPath, result)
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    refreshTree({ revealId: parentId && parentId !== rootId.value ? parentId : undefined })
    busy.value = false
  }
}

async function dropTreeNode(dragging: TreeNode, target: TreeNode, type: 'before' | 'after' | 'inner') {
  const node = dragging.data as FileNode
  const destination = target.data as FileNode
  const siblings = (type === 'inner' ? target.childNodes : target.parent?.childNodes ?? [])
    .map(item => item.data as FileNode)
  const { parentId, parentPath, beforeId } = computeDropPosition(
    node,
    destination,
    type,
    siblings,
    rootId.value,
  )
  await performNodeMove(node, parentId, parentPath, beforeId)
}

async function reorderSheetNode(direction: 'up' | 'down') {
  const node = sheetNode.value
  const siblings = sheetSiblings.value
  if (!node) return
  const plan = computeSiblingReorderBeforeId(siblings, node.id, direction)
  if (!plan.ok) return
  closeMobileSheet()
  const parentId = node.parentId ?? rootId.value
  const parentPath = node.path.split('/').slice(0, -1).join('/')
  await performNodeMove(node, parentId, parentPath, plan.beforeId)
}

async function confirmMobileMove(target: { parentId: string; parentPath: string }) {
  const node = moveTargetNode.value
  if (!node) return
  closeMobileSheet()
  await performNodeMove(node, target.parentId, target.parentPath, null)
}

function editMetadata() {
  if (!selected.value) return
  metadataDescription.value = selected.value.description
  metadataTags.value = selected.value.tags.join('，')
  metadataOpen.value = true
}

async function saveMetadata() {
  const target = selected.value
  if (!target || busy.value) return
  const tags = metadataTags.value.split(/[,，]/).map(item => item.trim()).filter(Boolean)
  busy.value = true; clearFeedback()
  try {
    const result = await api<{ treeVersion: number; description: string; tags: string[] }>(
      '/v1/workspaces/' + workspaceId.value + '/files/nodes/' + target.id + '/metadata', {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'If-Match': '"v' + target.treeVersion + '"' },
        body: JSON.stringify({ description: metadataDescription.value, tags })
      })
    if (selected.value?.id === target.id) selected.value = { ...target, ...result }
    metadataOpen.value = false; refreshTree()
    message.value = '人工信息已保存。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}

async function search() {
  const q = searchQuery.value.trim()
  const tag = searchTag.value.trim()
  searchOpen.value = true
  if (!q && !tag) { searchRan.value = false; return }
  searchError.value = ''; busy.value = true
  try {
    if (shell && offlineNow.value) {
      if (tag || searchType.value === 'site' || searchType.value === 'workspace') {
        searchHits.value = []
        searchRan.value = true
        searchError.value = '离线搜索支持已缓存的文档正文。标签、工作空间和站点搜索需要联网。'
        return
      }
      searchHits.value = (await localSearch(q)).map(hit => ({
        workspaceId: hit.workspaceId, fileNodeId: hit.nodeId, siteId: null, path: null,
        name: hit.name, description: '', summary: hit.snippet, humanTags: [], generatedTags: [], type: 'document',
      }))
      searchRan.value = true
      return
    }
    const params = new URLSearchParams()
    if (q) params.set('q', q)
    if (tag) params.set('tag', tag)
    if (searchType.value) params.set('type', searchType.value)
    searchHits.value = (await api<{ results: SearchHit[] }>(`/v1/search?${params}`)).results
    searchRan.value = true
  } catch (cause) { searchError.value = errorText(cause) }
  finally { busy.value = false }
}

function searchByTag(tag: string) {
  searchQuery.value = ''
  searchTag.value = tag
  searchType.value = ''
  void search()
}

function selectSearchScope(type: string) {
  searchType.value = type
  if (searchQuery.value.trim() || searchTag.value.trim()) {
    void search()
  }
}

function applySearchFilters() {
  searchFilterOpen.value = false
  if (searchQuery.value.trim() || searchTag.value.trim()) {
    void search()
  }
}

function resetSearchFilters() {
  searchTag.value = ''
  searchType.value = ''
  searchFilterOpen.value = false
  if (searchQuery.value.trim()) {
    void search()
  } else {
    searchHits.value = []
    searchRan.value = false
    searchError.value = ''
  }
}

async function openHit(hit: SearchHit) {
  searchOpen.value = false
  if (hit.siteId) {
    await queueNavigation(() => router.push({
      name: 'sites', params: { siteId: hit.siteId }, query: { panel: 'preview' }
    }))
    return
  }
  if (!hit.workspaceId || !hit.fileNodeId) return
  if (hit.workspaceId !== workspaceId.value
    && !await switchWorkspace(hit.workspaceId, { navigate: false })) return
  await queueNavigation(() => {
    const query = currentQuery()
    if (hit.path) query.path = hit.path
    else delete query.path
    return router.push({
      name: 'file',
      params: { workspaceId: hit.workspaceId, fileId: hit.fileNodeId },
      query
    })
  })
}

const logoutGuard = useUnsyncedGuard()
const unsavedGuards = new Set<() => boolean | Promise<boolean>>()
provide(registerUnsavedGuardKey, guard => {
  unsavedGuards.add(guard)
  return () => { unsavedGuards.delete(guard) }
})
let logoutPending = false

async function logout() {
  if (logoutPending) return
  logoutPending = true
  try {
    for (const guard of unsavedGuards) {
      if (!await guard()) return
    }
    if (!shell && dirty.value && !await confirmAction('尚有未保存内容，确定退出吗？', '退出登录')) return
    // 设备令牌没有 session_id，桌面端必须走 Rust 的撤销命令，并在有未同步草稿时由用户选择取消/导出/放弃（§5.4、D-03）。
    if (isDesktopShell()) {
      const completed = await logoutGuard.start((confirmedVersion) => sessionLogout(confirmedVersion))
      if (!completed) return
    } else {
      await api<void>('/v1/auth/logout', { method: 'POST' })
    }
    emit('logout')
  } catch (cause) { error.value = errorText(cause) }
  finally { logoutPending = false }
}

function dismissResourceMenu(event: PointerEvent) {
  if (resourceMenu.value?.open && event.target instanceof Node && !resourceMenu.value.contains(event.target))
    resourceMenu.value.open = false
  if (editorMoreOpen.value && event.target instanceof Node && !editorMoreWrapRef.value?.contains(event.target))
    editorMoreOpen.value = false
}

function dismissOpenMenus(event: KeyboardEvent) {
  if (event.key === 'Escape') {
    resourceMenu.value?.removeAttribute('open')
    contextMenu.value = null
    if (editorMoreOpen.value) closeEditorMore(true)
  }
}

async function refreshDesktopSync() {
  if (!shell) return
  try {
    syncStatusList.value = await syncStatuses()
    pendingOps.value = syncStatusList.value.reduce((sum, item) => sum + item.pendingOps, 0)
    if (!scopeDirty.value) {
      offlineScope.value = syncStatusList.value
        .filter(item => item.syncMode !== 'none')
        .map(item => item.id)
    }
  } catch { pendingOps.value = 0 }
  if (!workspaceId.value) { conflictItems.value = []; return }
  try { conflictItems.value = await listConflicts(workspaceId.value) }
  catch { conflictItems.value = [] }
  // 保留用户已编辑的名字，只清理已解决冲突并补上默认值。
  for (const key of Object.keys(conflictNameDrafts)) {
    if (!conflictItems.value.some(item => item.id === key)) delete conflictNameDrafts[key]
  }
  for (const item of conflictItems.value) {
    if (!conflictNameDrafts[item.id]) {
      conflictNameDrafts[item.id] = defaultConflictCopyName(item.fileName, item.nodeId)
    }
  }
  void refreshDesktopImage()
}

function toggleOfflineScope(id: string, checked: boolean) {
  const next = new Set(offlineScope.value)
  if (checked) next.add(id)
  else next.delete(id)
  offlineScope.value = [...next]
  scopeDirty.value = true
}

/** 离线范围是一次性选择：未勾选的空间回到仅在线（§7.1）。 */
async function saveOfflineScope() {
  if (scopeBusy.value) return
  scopeBusy.value = true
  clearFeedback()
  try {
    await setOfflineWorkspaces(offlineScope.value)
    scopeDirty.value = false
    message.value = '离线范围已更新，勾选的空间会在下次同步时缓存正文。'
    await refreshDesktopSync()
    if (workspaceId.value && offlinePinned.value) await syncWorkspaceNow()
    refreshTree()
  } catch (cause) { error.value = errorText(cause) }
  finally { scopeBusy.value = false }
}

/** 权限撤销后的草稿在应用内不可读，只能导出到用户选择的目录（§7.5）。 */
async function exportDrafts(item: SyncStatus) {
  if (scopeBusy.value) return
  scopeBusy.value = true
  clearFeedback()
  try {
    const count = await exportSyncDrafts(item.id)
    message.value = count > 0
      ? `已导出 ${count} 个本地草稿到所选目录。`
      : '该空间没有待导出的本地草稿。'
  } catch (cause) { error.value = errorText(cause) }
  finally { scopeBusy.value = false }
}

let imageObjectVersion = 0
let imageObjectKey = ''
/** 释放当前 object URL，并让在途加载失效：旧请求返回后不会再装到新选择上。 */
function clearSelectedImage() {
  imageObjectVersion++
  imageObjectKey = ''
  if (selectedImageObjectUrl.value) URL.revokeObjectURL(selectedImageObjectUrl.value)
  selectedImageObjectUrl.value = ''
}

async function refreshDesktopImage() {
  if (!shell) return
  const node = selected.value
  if (!node || node.kind !== 3 || imageHostedLocally.value) { clearSelectedImage(); return }
  const key = `${workspaceId.value}:${node.id}:${fileTag.value}`
  if (key === imageObjectKey && selectedImageObjectUrl.value) return
  const version = ++imageObjectVersion
  try {
    const response = await raw(fileUrl(workspaceId.value, node.path))
    if (!response.ok) return
    const url = URL.createObjectURL(await response.blob())
    if (version !== imageObjectVersion) { URL.revokeObjectURL(url); return }
    if (selectedImageObjectUrl.value) URL.revokeObjectURL(selectedImageObjectUrl.value)
    imageObjectKey = key
    selectedImageObjectUrl.value = url
  } catch { /* 取不到就保持空图，由界面提示说明原因。 */ }
}

/** 本地协议取不到（租约过期、缓存缺正文）时改走已认证通道。 */
function onImageError() {
  if (!shell || imageFallback.value) return
  imageFallback.value = true
  void refreshDesktopImage()
}

function relativeToWorkspacePath(documentPath: string, reference: string): string | null {
  const parts = documentPath.split('/').slice(0, -1)
  for (const segment of reference.split('/')) {
    if (segment === '' || segment === '.') continue
    if (segment === '..') {
      if (!parts.length) return null
      parts.pop()
      continue
    }
    parts.push(segment)
  }
  return parts.length ? parts.join('/') : null
}

function blobToDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result))
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(blob)
  })
}

async function refreshPreviewImages() {
  // 先取消上一轮在途请求：切换节点、切换空间或卸载后旧结果不得覆盖新文档。
  const { signal, generation } = previewImageRefresher.begin()
  const isCurrent = () => previewImageRefresher.isCurrent(generation) && !signal.aborted
  if (!shell) { previewImages.value = {}; return }
  const node = selected.value
  if (!node || (node.kind !== 1 && node.kind !== 2)) { previewImages.value = {}; return }
  const htmlSource = viewedRevision.value && !viewedRevision.value.isCurrent
    ? viewedRevisionText.value
    : savedSource.value
  const references = collectImageReferences(htmlSource, node.kind)
  if (!references.length) { previewImages.value = {}; return }
  // 有界并发（4）替代串行瀑布；单张失败不影响其它图片与正文。生成代次在每次 await 之后都复核，
  // 桌面 raw 传输没有真实 IPC 取消，过期完成的图片不得合并进新文档（SOL-R2-04）。
  const map = await collectPreviewImageMap({
    references,
    resolvePath: reference => relativeToWorkspacePath(node.path, reference) || null,
    load: async path => {
      const response = await raw(fileUrl(workspaceId.value, path), { signal })
      if (!isCurrent() || !response.ok) return null
      return await response.blob()
    },
    isCurrent,
    blobToDataUrl,
  })
  if (!map) return
  previewImages.value = map
}

async function syncWorkspaceNow() {
  if (!workspaceId.value || syncBusy.value) return
  syncBusy.value = true
  clearFeedback()
  try {
    const result = await syncNow(workspaceId.value)
    message.value = result.retryAfterSeconds
      ? `同步暂时受限，约 ${Math.ceil(result.retryAfterSeconds / 60)} 分钟后重试。`
      : '已同步。'
    await loadWorkspaces()
    refreshTree()
  } catch (cause) { error.value = errorText(cause) }
  finally {
    syncBusy.value = false
    try { emit('desktopAccess', await desktopAccessStatus()) }
    catch (cause) { if (!error.value) error.value = errorText(cause) }
    await refreshDesktopSync()
  }
}

async function applyConflict(
  item: ConflictItem,
  action: 'keep_server' | 'keep_local' | 'save_copy',
  copySourceName?: string | null,
  targetName?: string | null,
  parentId?: string | null,
): Promise<boolean> {
  if (!workspaceId.value) return false
  clearFeedback()
  const trimmedTarget = targetName?.trim() ?? ''
  // save_copy 总是使用可编辑目标名；keep_local 只在同名冲突（name_taken）时需要改名。
  const copyName = action === 'save_copy'
    ? trimmedTarget || defaultConflictCopyName(copySourceName ?? item.fileName, item.nodeId)
    : item.kind === 'name_taken' && trimmedTarget
      ? trimmedTarget
      : undefined
  try {
    await resolveConflict(item.id, action, workspaceId.value, copyName, parentId)
    message.value = action === 'save_copy' ? '已另存为副本，服务器版本未改动。' : '冲突已处理。'
    await refreshDesktopSync()
    refreshTree()
    if (!conflictItems.value.length) conflictOpen.value = false
    return true
  } catch (cause) {
    error.value = errorText(cause)
    return false
  }
}

async function openDesktopConflictDiff(item: ConflictItem) {
  if (!workspaceId.value) return
  desktopConflictItem.value = item
  desktopConflictData.value = null
  desktopConflictError.value = ''
  desktopConflictOpen.value = true
  desktopConflictLoading.value = true
  try {
    desktopConflictData.value = await readConflictContents(workspaceId.value, item.id)
  } catch (cause) {
    desktopConflictError.value = errorText(cause)
  } finally {
    desktopConflictLoading.value = false
  }
}

async function resolveDesktopConflictDiff(action: 'keep_server' | 'keep_local' | 'save_copy',
  targetName?: string, parentId?: string | null) {
  const item = desktopConflictItem.value
  if (!item || desktopConflictBusy.value) return
  // 另存副本必须落到一个真实目录：空 ID 会让 outbox 误用已被删除的原父目录（SOL-R3-12）。
  if (action === 'save_copy' && !parentId) {
    desktopConflictError.value = '请选择一个有效的保存位置。'
    return
  }
  desktopConflictBusy.value = true
  desktopConflictError.value = ''
  try {
    const ok = await applyConflict(item, action, desktopConflictData.value?.fileName, targetName, parentId)
    if (ok) {
      desktopConflictOpen.value = false
      desktopConflictItem.value = null
      desktopConflictData.value = null
    } else if (error.value) {
      desktopConflictError.value = error.value
    }
  } finally {
    desktopConflictBusy.value = false
  }
}

watch(() => props.desktopAccess, (status, previous) => {
  if (shell && status === 'online' && previous !== 'online') {
    void loadWorkspaces(true).catch(cause => { error.value = errorText(cause) })
  }
})

function applyRevisionSync(revision: RevisionSynced) {
  if (!selected.value || !matchingRevision(revision, workspaceId.value, selected.value.id, fileTag.value)) return
  fileTag.value = revision.serverEtag
  selected.value.currentRevisionId = revision.serverRevisionId
}

onMounted(async () => {
  document.addEventListener('pointerdown', dismissResourceMenu)
  document.addEventListener('keydown', dismissOpenMenus)
  try { await loadWorkspaces() }
  catch (cause) { error.value = errorText(cause) }
  routeReady.value = true
  await applyRoute()
  if (shell) {
    if (desktopIpcAvailable()) {
      void listen<RevisionSynced>('desktop:revision-synced', event => applyRevisionSync(event.payload)).then(unlisten => {
        if (revisionListenerDisposed) unlisten()
        else unlistenRevision = unlisten
      }).catch(cause => { error.value = errorText(cause) })
    }
    await refreshDesktopSync()
    syncTimer = setInterval(() => { void refreshDesktopSync() }, 30000)
    stopUpdateMonitor = startDesktopUpdateMonitor()
  }
})
watch(
  () => [route.name, route.params.workspaceId, route.params.fileId, route.params.siteId],
  () => { if (routeReady.value) void applyRoute() }
)
watch(
  () => [route.query.panel, route.query.rev, route.query.compare],
  () => { if (routeReady.value && selected.value) syncHistoryStateFromRoute() }
)
watch(
  () => [selected.value?.id, selected.value?.path, fileTag.value, offlinePinned.value],
  () => {
    imageFallback.value = false
    void refreshDesktopImage()
  }
)
watch(
  () => [selected.value?.id, savedSource.value, viewedRevisionText.value, viewedRevision.value?.id, workspaceId.value],
  () => { void refreshPreviewImages() }
)
onUnmounted(() => {
  revisionListenerDisposed = true
  unlistenRevision?.()
  if (shell) void flushEditorBuffers().catch(() => {})
  clearFloatingPopovers()
  // 卸载后禁止在途树请求与预览图片池继续回写。
  treeGuard.invalidate()
  previewImageRefresher.cancel()
  annotationLayer?.detach()
  annotationLayer = null
  if (syncTimer) clearInterval(syncTimer)
  syncTimer = null
  stopUpdateMonitor?.()
  stopUpdateMonitor = null
  clearSelectedImage()
  revokeViewedImageUrl()
  document.removeEventListener('pointerdown', dismissResourceMenu)
  document.removeEventListener('keydown', dismissOpenMenus)
  previewScrollWindow?.removeEventListener('scroll', onPreviewScroll)
  previewScrollDocument?.removeEventListener('scroll', onPreviewScroll)
  previewScrollDocument = null
  scrollSync.dispose()
})
</script>

<template>
  <div class="workbench" :class="{ 'is-compact': isCompact }">
    <header v-if="!isCompact" class="app-header">
      <div class="brand"><span class="brand-mark" aria-hidden="true">知</span><span>知识工作台</span></div>
      <form class="search-form" role="search" @submit.prevent="search">
        <label class="sr-only" for="global-search">搜索知识</label>
        <input id="global-search" v-model="searchQuery" type="search" placeholder="搜索空间、文档、站点和标签" />
        <button type="submit" class="secondary-button" :disabled="busy">搜索</button>
      </form>
      <button v-if="shell" type="button" class="desktop-sync-status" :title="offlineNow ? '已离线，知识库编辑暂存本机' : '桌面端同步状态'" @click="conflictOpen = true; void refreshDesktopSync()">
        <span>{{ offlineNow ? '离线' : '在线' }}</span>
        <span>待同步 {{ pendingOps }}</span>
        <span v-if="conflictItems.length" class="desktop-sync-conflicts">冲突 {{ conflictItems.length }}</span>
        <span v-if="currentRevoked" class="desktop-sync-conflicts">权限已撤销</span>
        <span v-else-if="leaseExpired" class="desktop-sync-conflicts">离线副本已过期</span>
      </button>
      <!-- SiteManager 已移到 header 之外，手机端也要能打开，这里不再重复渲染。 -->
      <div class="account">
        <a class="account-guide-link" href="/welcome">指南</a>
        <RouterLink class="account-guide-link" :to="{ name: 'settings' }" title="个人中心">{{ me.displayName }}</RouterLink>
        <button class="text-button" @click="logout">退出</button>
      </div>
    </header>

    <!-- 站点管理弹窗在手机端也要可用，因此不放在仅桌面渲染的 app-header 内。 -->
    <SiteManager ref="siteManager" :trigger="false" @closed="loadSites" />

    <MobileTopBar
      v-if="isCompact"
      :title="mobileTitle"
      :subtitle="mobileSubtitle"
      :show-back="mobileShowBack"
      :back-label="mobileBackLabel"
      @back="mobileBack"
    >
      <template #actions>
        <button
          v-if="shell"
          type="button"
          class="desktop-sync-status mobile-sync-status"
          :title="offlineNow ? '当前离线：读取走本地缓存，保存先写入本机队列' : '桌面端同步状态'"
          aria-label="离线同步状态"
          @click="conflictOpen = true; void refreshDesktopSync()"
        >
          <span>{{ offlineNow ? '离线' : '在线' }}</span>
          <span v-if="pendingOps">{{ pendingOps }}</span>
          <span v-if="conflictItems.length || currentRevoked || leaseExpired" class="desktop-sync-conflicts">!</span>
        </button>
        <template v-if="area === 'knowledge'">
          <button v-if="showMobileTree" type="button" class="mobile-top-action" aria-label="搜索知识" @click="openSearchDialog">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>
          </button>
          <button v-if="showMobileTree" type="button" class="mobile-top-action" aria-label="账户与更多" @click="mobileSheet = 'account'">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="5" r="1.5"/><circle cx="12" cy="12" r="1.5"/><circle cx="12" cy="19" r="1.5"/></svg>
          </button>
          <template v-else>
            <button
              v-if="fileIsText"
              type="button"
              class="mobile-top-action mobile-thread-btn"
              :class="{ active: showDiscussion }"
              :aria-pressed="showDiscussion"
              :aria-label="openThreadCount ? `讨论与批注（${openThreadCount} 条待解决）` : '讨论与批注'"
              @click="showDiscussion = !showDiscussion"
            >
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 5h16v11H9l-5 4V5zM8 9h8M8 12h5"/></svg>
              <span v-if="openThreadCount > 0" class="mobile-top-badge">{{ openThreadCount > 99 ? '99+' : openThreadCount }}</span>
            </button>
            <button type="button" class="mobile-top-action" aria-label="更多文档操作" @click="mobileSheet = 'document'">
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="5" r="1.5"/><circle cx="12" cy="12" r="1.5"/><circle cx="12" cy="19" r="1.5"/></svg>
            </button>
          </template>
        </template>
        <template v-else-if="area === 'sites'">
          <button v-if="siteId" type="button" class="mobile-top-text" @click="runSiteManage">管理站点</button>
          <button type="button" class="mobile-top-action" :aria-label="siteId ? '更多站点操作' : '账户与更多'" @click="mobileSheet = siteId ? 'site' : 'account'">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="5" r="1.5"/><circle cx="12" cy="12" r="1.5"/><circle cx="12" cy="19" r="1.5"/></svg>
          </button>
        </template>
        <button v-else type="button" class="mobile-top-action" aria-label="账户与更多" @click="mobileSheet = 'account'">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="5" r="1.5"/><circle cx="12" cy="12" r="1.5"/><circle cx="12" cy="19" r="1.5"/></svg>
        </button>
      </template>
    </MobileTopBar>

    <DesktopUpdateBanner v-if="shell" />

    <nav v-if="area === 'knowledge'" class="mobile-panels" aria-label="工作区面板">
      <button :aria-current="currentPanel === 'tree' ? 'page' : undefined" @click="previewFullscreen = false; currentPanel = 'tree'">文件树</button>
      <button :aria-current="currentPanel === 'source' ? 'page' : undefined" :disabled="!fileIsText || selected?.previewOnly" @click="previewFullscreen = false; currentPanel = 'source'">源码</button>
      <button :aria-current="currentPanel === 'preview' ? 'page' : undefined" :disabled="!hasFile" @click="currentPanel = 'preview'">预览</button>
    </nav>
    <nav v-else-if="area === 'sites'" class="mobile-panels site-mobile-panels" aria-label="站点面板">
      <button :aria-current="sitePanel === 'list' ? 'page' : undefined" @click="sitePanel = 'list'">站点列表</button>
      <button :aria-current="sitePanel === 'preview' ? 'page' : undefined" :disabled="!selectedSite" @click="sitePanel = 'preview'">预览</button>
    </nav>

    <div class="workbench-body" @click="workspaceMenuOpen = false">
      <nav class="section-nav" aria-label="一级菜单">
        <button class="section-nav-item" :class="{ active: area === 'knowledge' }" :aria-current="area === 'knowledge' ? 'page' : undefined" @click="activateArea('knowledge')">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="4" width="8" height="7" rx="1.5"/><rect x="13" y="4" width="8" height="7" rx="1.5"/><rect x="3" y="13" width="8" height="7" rx="1.5"/><rect x="13" y="13" width="8" height="7" rx="1.5"/></svg>
          <span>知识库</span>
        </button>
        <button class="section-nav-item" :class="{ active: area === 'tasks' }" :aria-current="area === 'tasks' ? 'page' : undefined" @click="activateArea('tasks')">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m3 7 2 2 4-5M12 7h9M3 16l2 2 4-5M12 16h9"/></svg>
          <span>任务</span>
        </button>
        <button class="section-nav-item" :class="{ active: area === 'sites' }" :aria-current="area === 'sites' ? 'page' : undefined" @click="activateArea('sites')">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2"/><path d="M3 9h18M9 9v11M14 14h4M14 17h4"/></svg>
          <span>站点</span>
        </button>
        <button class="section-nav-item section-nav-settings" :class="{ active: area === 'settings' }" :aria-current="area === 'settings' ? 'page' : undefined" @click="activateArea('settings')">
          <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="12" cy="12" r="3"/><path d="M10 2h4l.6 2.2 1.9.8 2-.9 2.8 2.8-.9 2 .8 1.9 2.2.6v4l-2.2.6-.8 1.9.9 2-2.8 2.8-2-.9-1.9.8-.6 2.2h-4l-.6-2.2-1.9-.8-2 .9-2.8-2.8.9-2-.8-1.9L1 14v-4l2.2-.6.8-1.9-.9-2L5.9 3l2 .9 1.9-.8z"/></svg>
          <span>设置</span>
        </button>
      </nav>
      <!-- 文件树保持挂载：切换底部栏目再回来时保留展开与滚动上下文（design §5.2 / §5.4）。 -->
      <aside
        v-show="area === 'knowledge'"
        class="sidebar knowledge-sidebar"
        :class="{ 'mobile-hidden': currentPanel !== 'tree', 'sidebar-collapsed': fileSidebarCollapsed }"
        :style="knowledgeSidebarStyle"
        aria-label="工作空间与文件"
        @scroll.passive="cancelTreeTouch"
      >
        <div v-if="!isCompact" class="sidebar-head">
          <span v-if="!fileSidebarCollapsed" class="sidebar-heading">文件导航</span>
          <div class="sidebar-head-tools">
            <button
              type="button"
              class="sidebar-toggle-button"
              :title="fileSidebarCollapsed ? '展开文件面板' : '收起文件面板'"
              :aria-label="fileSidebarCollapsed ? '展开文件面板' : '收起文件面板'"
              :aria-expanded="!fileSidebarCollapsed"
              @click="toggleFileSidebar"
            >
              <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
                <rect x="2" y="2.5" width="12" height="11" rx="1.6" stroke="currentColor" stroke-width="1.35" />
                <path d="M6 2.5V13.5" stroke="currentColor" stroke-width="1.35" />
              </svg>
            </button>
          </div>
        </div>
        <div class="sidebar-section">
          <button v-if="isCompact" type="button" class="mobile-tree-search-pill" aria-label="搜索知识" @click="openSearchDialog">
            <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>
            <span>搜索文档、标签或正文…</span>
          </button>
          <div class="workspace-switch-row">
            <div class="workspace-switch" @click.stop @keydown.esc="workspaceMenuOpen = false">
              <button class="workspace-switch-button" aria-label="切换工作空间" :aria-expanded="workspaceMenuOpen" @click="workspaceMenuOpen = !workspaceMenuOpen">
                <span class="workspace-avatar" aria-hidden="true">{{ workspace?.name.slice(0, 1) ?? '空' }}</span><span class="workspace-switch-name">{{ workspace?.name ?? '选择空间' }}</span><span class="workspace-chevron" aria-hidden="true"><svg viewBox="0 0 16 16" fill="none"><path d="m4 6 4 4 4-4" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg></span>
              </button>
              <div v-if="workspaceMenuOpen" class="workspace-switch-menu" role="menu">
                <button v-for="item in workspaces" :key="item.id" role="menuitem" :class="{ active: item.id === workspaceId }" @click="selectWorkspace(item.id)">{{ item.name }}</button>
              </div>
            </div>
            <WorkspaceManager :workspace="workspace" :default-id="defaultWorkspaceId" :archive="archiveWorkspace" @share="fileShareDialog?.show(null, workspaceId, workspace?.name)" @refresh="loadWorkspaces" @created="onWorkspaceCreated" />
          </div>
        </div>
        <div class="sidebar-section file-section">
          <div class="section-heading"><span class="section-label">文件</span>
            <div class="file-tools">
              <button class="icon-button" title="刷新文件树" aria-label="刷新文件树" @click="refreshTree()">↻</button>
              <details v-if="canWrite" ref="resourceMenu" class="resource-menu">
                <summary title="新建或上传" aria-label="新建或上传资源">＋</summary>
                <div class="resource-menu-items">
                  <span>新建</span>
                  <button aria-label="新建 Markdown 文档" @click="openCreate('markdown')">Markdown 文档</button>
                  <button aria-label="新建 HTML 文档" @click="openCreate('html')">HTML 文档</button>
                  <span>上传</span>
                  <button aria-label="上传文档" @click="beginTextUpload()">上传文档</button>
                  <button aria-label="上传图片" @click="beginImageUpload(false)">上传图片</button>
                  <button aria-label="上传文件或附件" @click="beginAssetUpload()">上传文件 / 附件</button>
                </div>
              </details>
            </div>
          </div>
          <div v-if="canWrite">
            <input ref="textInput" type="file" accept=".md,.html,text/markdown,text/html" hidden @change="uploadText" />
            <input ref="imageInput" type="file" accept="image/png,image/jpeg,image/gif,image/webp" hidden @change="uploadImage" />
            <input ref="assetInput" type="file" accept=".md,.html,.png,.jpg,.jpeg,.gif,.webp,.pdf,.pptx,.mp4,.mp3,.m4a,.ppt,.doc,.xls,.docx,.xlsx,.odt,.ods,.odp,.rtf,.txt,.csv,.tsv,.json,.xml,.yaml,.yml,.log,.sql,.tex,.bmp,.avif,.tif,.tiff,.heic,.ico,.webm,.mov,.avi,.mkv,.flv,.wmv,.m4v,.wav,.ogg,.opus,.flac,.aac,.zip,.rar,.7z,.tar,.gz,.tgz,.psd,.ai,.sketch,.fig,.dwg,.bin" hidden @change="uploadAsset" />
          </div>
          <div v-if="isCompact" class="mobile-tree-context">
            <span>位置</span>
            <strong>{{ selected && selected.kind === 0 ? selected.path : workspace?.name ?? '知识库' }}</strong>
          </div>
          <ElTree ref="treeRef" :key="treeKey" lazy node-key="id" :indent="isCompact ? 12 : 14" :load="loadNode" :props="{ label: 'name', isLeaf: 'isLeaf' }"
            :default-expanded-keys="restoredExpandedKeys" :auto-expand-parent="false" :current-node-key="selected?.id"
            highlight-current :draggable="!isCompact" :allow-drag="allowTreeDrag" :allow-drop="allowTreeDrop" :expand-on-click-node="false"
            @node-click="openNode"
            @node-contextmenu="openTreeMenu" @node-drop="dropTreeNode">
            <template #default="{ data }">
              <span class="tree-item" tabindex="0" @keydown="openTreeKeyboardMenu($event, data)" @touchstart.passive="startTreeTouch($event, data)" @touchend="cancelTreeTouch" @touchcancel="cancelTreeTouch" @touchmove="cancelTreeTouch"><span class="file-icon" :class="`file-kind-${data.kind}`" aria-hidden="true">{{ data.kind === 0 ? (isCompact ? '▤' : '▸') : data.kind === 3 ? '▧' : data.kind === 4 ? '▣' : data.kind === 2 ? '⌘' : 'M' }}</span><span class="tree-name">{{ data.name }}</span><button v-if="isCompact" type="button" class="tree-more-button" :aria-label="`更多操作：${data.name}`" title="更多操作" @touchstart.stop @touchend.stop @click.stop="openSheetNode(data)">⋯</button></span>
            </template>
          </ElTree>
        </div>
      </aside>
      <div
        v-if="area === 'knowledge' && !isCompact && !fileSidebarCollapsed"
        class="sidebar-resizer"
        :class="{ 'is-resizing': knowledgeSidebarResize.resizing.value }"
        role="separator"
        aria-orientation="vertical"
        aria-label="调整文件面板宽度"
        :aria-valuenow="knowledgeSidebarResize.width.value"
        :aria-valuemin="knowledgeSidebarResize.minWidth"
        :aria-valuemax="knowledgeSidebarResize.maxWidth.value"
        tabindex="0"
        @pointerdown="knowledgeSidebarResize.onPointerDown"
        @dblclick="knowledgeSidebarResize.reset"
        @keydown="knowledgeSidebarResize.onKeyDown"
      />

      <aside v-if="area === 'sites' && !offlineNow" class="sidebar site-sidebar" :class="{ 'mobile-hidden': sitePanel !== 'list' }" aria-label="站点列表">
        <div class="sidebar-section site-list-head">
          <div class="section-heading"><h2>站点</h2><button class="icon-button" aria-label="新建站点" title="新建站点" @click="siteManager?.show()">＋</button></div>
          <p>选择站点，查看当前发布版本。</p>
        </div>
        <p v-if="siteError && !selectedSite" class="status-banner error" role="alert">{{ siteError }}</p>
        <div class="site-list" role="list">
          <button v-for="site in sites" :key="site.id" class="site-list-item" :class="{ active: site.id === siteId }"
            :aria-current="site.id === siteId ? 'page' : undefined" @click="selectSite(site.id)">
            <span class="site-list-icon" aria-hidden="true">▣</span>
            <span class="site-list-copy"><strong>{{ site.title }}</strong><small>{{ site.currentReleaseId ? (site.isPublic ? '已发布 · 公开' : '已发布 · 私有') : '尚未发布' }}</small></span>
          </button>
          <p v-if="!sites.length" class="site-list-empty">还没有站点。点击右上角「＋」创建。</p>
        </div>
      </aside>

      <main v-show="area === 'knowledge'" class="content-pane" :class="{ 'mobile-hidden': currentPanel === 'tree', 'preview-fullscreen': previewFullscreen }">
        <div v-if="selected" class="document-header">
          <h1 class="document-name" :title="selected.path">{{ selected.path }}</h1>
          <div class="document-actions">
            <button v-if="selected.kind !== 0 && !fileIsText" type="button" class="toolbar-icon-button document-icon-button" aria-label="版本历史" :title="currentRevisionNumber !== null ? `版本历史 (v${currentRevisionNumber})` : '版本历史'" @click="openHistory()"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l3 2"/></svg></button>
            <button v-if="selected.kind !== 0 && !selected.previewOnly" type="button" class="toolbar-icon-button document-icon-button" aria-label="下载" title="下载" @click="downloadSelected"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 3v12m0 0 4-4m-4 4-4-4M4 17v3h16v-3" /></svg></button>
            <button v-if="canShare" type="button" class="toolbar-icon-button document-icon-button" aria-label="分享" title="分享" @click="openFileShare(selected)"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><circle cx="18" cy="5" r="2" /><circle cx="6" cy="12" r="2" /><circle cx="18" cy="19" r="2" /><path d="m8 11 8-5M8 13l8 5" /></svg></button>
            <button v-if="canWrite && canEditAssetMetadata(selected.kind)" type="button" class="secondary-button" @click="editMetadata">编辑信息</button>
            <button v-if="canWrite && selected.kind === 3" class="secondary-button" @click="beginImageUpload(true)">替换图片</button>
            <button v-if="selected.kind === 3" class="secondary-button" @click="copyImagePath">复制图片路径</button>
          </div>
        </div>
        <details v-if="selected && fileIsText" class="file-index-panel" :class="{ 'has-high-risk': fileIndex?.securityScan?.riskLevel === 'high' }">
          <summary><span>{{ fileIndex?.textIndexed ? '正文已索引' : '正文等待索引' }} ·
            {{ fileIndex?.generationState === 'complete' ? '摘要已生成' : fileIndex?.generationState === 'retrying' ? '生成失败，正在重试' : fileIndex?.generationState === 'empty' ? '无可摘要文本' : '等待摘要生成' }}
            <span v-if="fileIndex?.securityScan?.riskLevel === 'high'" class="security-risk-badge high">高危内容</span></span><span class="index-disclosure">文档信息 <span class="index-disclosure-chevron" aria-hidden="true"><svg viewBox="0 0 12 12" fill="none"><path d="M2.75 4.25L6 7.75L9.25 4.25" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg></span></span></summary>
          <div class="index-details">
            <section v-if="fileIndex?.securityScan?.riskLevel === 'high'" class="index-detail-group security-scan-alert" aria-label="安全扫描">
              <h2>安全扫描 <span class="security-risk-badge high">高危</span></h2>
              <p v-if="fileIndex.securityScan.categories.length"><strong>风险类型</strong><span>{{ fileIndex.securityScan.categories.map(securityCategoryLabel).join('、') }}</span></p>
              <ul v-if="fileIndex.securityScan.findings.length" class="security-finding-list">
                <li v-for="(finding, idx) in fileIndex.securityScan.findings" :key="idx">
                  <div class="security-finding-head">
                    <span class="security-finding-cat">{{ securityCategoryLabel(finding.category) }}</span>
                    <span class="security-finding-src">{{ securitySourceLabel(finding.source) }}</span>
                    <span>{{ finding.reason }}</span>
                  </div>
                  <code v-if="finding.evidence" class="security-finding-evidence">{{ finding.evidence }}</code>
                </li>
              </ul>
            </section>
            <section class="index-detail-group" aria-label="自动信息">
              <h2>自动信息</h2>
              <p><strong>摘要</strong><span>{{ fileIndex?.summary || '暂无自动摘要' }}</span></p>
              <div class="index-detail-tags"><strong>标签</strong><div v-if="fileIndex?.tags.length" class="index-tag-list"><button v-for="tag in fileIndex.tags" :key="tag" type="button" class="index-tag" :class="{ 'high-risk': isHighRiskTag(tag) }" :title="`搜索标签：${tag}`" @click="searchByTag(tag)">{{ tag }}</button></div><span v-else>暂无自动标签</span></div>
            </section>
            <section class="index-detail-group" aria-label="人工信息">
              <h2>人工信息</h2>
              <p><strong>简介</strong><span>{{ selected.description || '暂无人工简介' }}</span></p>
              <div class="index-detail-tags"><strong>标签</strong><div v-if="selected.tags.length" class="index-tag-list"><button v-for="tag in selected.tags" :key="tag" type="button" class="index-tag" :title="`搜索标签：${tag}`" @click="searchByTag(tag)">{{ tag }}</button></div><span v-else>暂无人工标签</span></div>
              <a v-if="canWrite" href="#" class="index-edit-link" @click.prevent="editMetadata">编辑人工信息</a>
            </section>
            <p v-if="indexError" class="form-error" role="alert">{{ indexError }}</p>
          </div>
        </details>
        <button
          v-if="isCompact && previewFullscreen"
          type="button"
          class="mobile-fullscreen-exit"
          aria-label="退出全屏"
          @click="previewFullscreen = false"
        >
          退出全屏
        </button>
        <div
          v-if="selected && fileIsText && !selected.previewOnly && (!isCompact || currentPanel === 'source')"
          ref="editorToolbarRef"
          class="editor-toolbar"
          :class="{ 'is-narrow': editorToolbarNarrow }"
        >
          <div v-if="isCompact" class="mobile-edit-bar">
            <button type="button" class="mobile-edit-back" @click="previewFullscreen = false; currentPanel = 'preview'">返回阅读</button>
            <span class="mobile-edit-status">
              <span v-if="dirty" class="mobile-unsaved-dot" aria-hidden="true"></span>
              {{ viewedRevision && !viewedRevision.isCurrent ? '历史只读' : dirty ? '未保存' : '已保存' }}
            </span>
            <button
              v-if="canWrite && !(viewedRevision && !viewedRevision.isCurrent)"
              type="button"
              class="primary-button mobile-edit-save"
              :disabled="!dirty || busy"
              @click="saveSource"
            >
              {{ busy ? '保存中' : '保存' }}
            </button>
          </div>
          <template v-else>
            <div class="desktop-tabs" role="tablist" aria-label="文档模式">
              <button type="button" role="tab" :aria-selected="currentPanel === 'source'" :class="{ active: currentPanel === 'source' }" @click="previewFullscreen = false; currentPanel = 'source'">源码</button>
              <button type="button" role="tab" :aria-selected="currentPanel === 'preview'" :class="{ active: currentPanel === 'preview' }" @click="currentPanel = 'preview'">预览</button>
              <button type="button" role="tab" :aria-selected="currentPanel === 'split'" :class="{ active: currentPanel === 'split' }" @click="previewFullscreen = false; currentPanel = 'split'">并排</button>
            </div>
            <div class="editor-toolbar-actions">
              <span v-if="dirty" class="unsaved-label">未保存</span>
              <template v-if="!editorToolbarNarrow">
                <div v-if="currentPanel === 'preview' || currentPanel === 'split'" class="preview-controls">
                  <button type="button" class="preview-theme-switch" :class="{ 'is-dark': previewTheme === 'dark' }" role="switch" :aria-checked="previewTheme === 'dark'" aria-label="深色预览" :title="previewTheme === 'dark' ? '切换为浅色预览' : '切换为深色预览'" @click="previewTheme = previewTheme === 'dark' ? 'light' : 'dark'">
                    <span class="preview-theme-thumb" aria-hidden="true"></span>
                    <span class="preview-theme-icon preview-theme-sun" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M4.9 4.9l1.4 1.4m11.4 11.4 1.4 1.4M2 12h2m16 0h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/></svg></span>
                    <span class="preview-theme-icon preview-theme-moon" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none"><path d="M20.2 15.2A8.5 8.5 0 0 1 8.8 3.8 8.5 8.5 0 1 0 20.2 15.2Z" /></svg></span>
                  </button>
                  <button type="button" class="toolbar-icon-button preview-wide-toggle" :class="{ active: previewWide }" :aria-pressed="previewWide" aria-label="不限宽度" title="不限宽度" @click="previewWide = !previewWide"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M8 5H4v14h4M16 5h4v14h-4M8 12h8"/></svg></button>
                  <button type="button" class="toolbar-icon-button" :class="{ active: previewFullscreen }" :aria-pressed="previewFullscreen" :aria-label="previewFullscreen ? '退出全屏' : '全屏查看'" :title="previewFullscreen ? '退出全屏' : '全屏查看'" @click="previewFullscreen = !previewFullscreen; currentPanel = 'preview'"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path v-if="!previewFullscreen" d="M4 9V4h5m6 0h5v5M4 15v5h5m6 0h5v-5"/><path v-else d="M9 4v5H4m16 0h-5V4M4 15h5v5m6 0v-5h5"/></svg></button>
                  <button type="button" class="toolbar-icon-button" :class="{ active: showDiscussion }" :aria-pressed="showDiscussion" aria-label="讨论与批注" :title="`讨论与批注（未解决 ${pendingSelection ? 1 : 0} 处选区）`" @click="showDiscussion = !showDiscussion"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 5h16v11H9l-5 4V5zM8 9h8M8 12h5"/></svg></button>
                </div>
                <button type="button" class="toolbar-icon-button" :class="{ active: historyOpen }" :aria-pressed="historyOpen" aria-label="版本历史" :title="currentRevisionNumber !== null ? `版本历史 (v${currentRevisionNumber})` : '版本历史'" @click="openHistory()"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l3 2"/></svg></button>
                <button v-if="canWrite && !(viewedRevision && !viewedRevision.isCurrent)" type="button" class="toolbar-icon-button" aria-label="重新载入" title="重新载入" @click="reloadSource"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M20 11a8 8 0 1 1-2.5-5.8M20 4v6h-6"/></svg></button>
              </template>
              <template v-else>
                <button
                  v-if="currentPanel === 'preview' || currentPanel === 'split'"
                  type="button"
                  class="toolbar-icon-button"
                  :class="{ active: showDiscussion }"
                  :aria-pressed="showDiscussion"
                  aria-label="讨论与批注"
                  :title="`讨论与批注（未解决 ${pendingSelection ? 1 : 0} 处选区）`"
                  @click="showDiscussion = !showDiscussion"
                >
                  <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 5h16v11H9l-5 4V5zM8 9h8M8 12h5"/></svg>
                </button>
                <div ref="editorMoreWrapRef" class="toolbar-more-wrap">
                  <button
                    ref="editorMoreTriggerRef"
                    type="button"
                    class="toolbar-more-btn"
                    :class="{ active: editorMoreOpen || editorMoreHasActive }"
                    aria-label="更多工具"
                    title="更多工具"
                    aria-haspopup="menu"
                    :aria-expanded="editorMoreOpen"
                    @click="editorMoreOpen = !editorMoreOpen"
                  >
                    <span>更多工具</span>
                    <span v-if="editorMoreHasActive" class="toolbar-more-dot" aria-hidden="true"></span>
                  </button>
                  <div v-if="editorMoreOpen" class="toolbar-more-menu" role="menu" aria-label="更多文档工具">
                    <template v-if="currentPanel === 'preview' || currentPanel === 'split'">
                      <button
                        type="button"
                        role="menuitemcheckbox"
                        class="toolbar-more-item"
                        :class="{ active: previewTheme === 'dark' }"
                        :aria-checked="previewTheme === 'dark'"
                        @click="previewTheme = previewTheme === 'dark' ? 'light' : 'dark'; closeEditorMore()"
                      >
                        <span>深色预览</span>
                        <span class="toolbar-more-state">{{ previewTheme === 'dark' ? '已开启' : '关闭' }}</span>
                      </button>
                      <button
                        type="button"
                        role="menuitemcheckbox"
                        class="toolbar-more-item"
                        :class="{ active: previewWide }"
                        :aria-checked="previewWide"
                        @click="previewWide = !previewWide; closeEditorMore()"
                      >
                        <span>不限宽度</span>
                        <span class="toolbar-more-state">{{ previewWide ? '已开启' : '关闭' }}</span>
                      </button>
                      <button
                        type="button"
                        role="menuitemcheckbox"
                        class="toolbar-more-item"
                        :class="{ active: previewFullscreen }"
                        :aria-checked="previewFullscreen"
                        @click="previewFullscreen = !previewFullscreen; currentPanel = 'preview'; closeEditorMore()"
                      >
                        <span>{{ previewFullscreen ? '退出全屏' : '全屏查看' }}</span>
                        <span v-if="previewFullscreen" class="toolbar-more-state">✓</span>
                      </button>
                    </template>
                    <button
                      type="button"
                      role="menuitem"
                      class="toolbar-more-item"
                      :class="{ active: historyOpen }"
                      @click="closeEditorMore(); openHistory()"
                    >
                      <span>{{ currentRevisionNumber !== null ? `版本历史 (v${currentRevisionNumber})` : '版本历史' }}</span>
                      <span v-if="historyOpen" class="toolbar-more-state">已打开</span>
                    </button>
                    <button
                      v-if="canWrite && !(viewedRevision && !viewedRevision.isCurrent)"
                      type="button"
                      role="menuitem"
                      class="toolbar-more-item"
                      @click="closeEditorMore(); reloadSource()"
                    >
                      <span>重新载入</span>
                    </button>
                  </div>
                </div>
              </template>
              <button v-if="canWrite && !(viewedRevision && !viewedRevision.isCurrent)" type="button" class="toolbar-icon-button save-icon-button" :disabled="!dirty || busy" :aria-label="busy ? '保存中' : '保存'" :title="busy ? '保存中' : '保存'" @click="saveSource"><svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4 4h13l3 3v13H4zM7 4v6h9V4M7 20v-7h10v7"/></svg></button>
            </div>
          </template>
        </div>
        <div v-if="selected && viewedRevision && !viewedRevision.isCurrent" class="history-snapshot-banner" role="status">
          <div class="history-snapshot-copy">
            <span class="history-snapshot-pill">只读历史快照</span>
            <span>
              正在查看 <strong>v{{ viewedRevision.revisionNumber }}</strong> ·
              {{ formatTimestamp(viewedRevision.createdAt) }} ·
              {{ viewedRevision.authorDisplayName }}
              <template v-if="viewedRevision.note">（{{ viewedRevision.note }}）</template>
            </span>
          </div>
          <div class="history-snapshot-actions">
            <button v-if="!historyOffline" type="button" class="secondary-button" @click="openHistory(viewedRevision.id)">打开对比</button>
            <button v-if="selected.kind !== 0 && !selected.previewOnly && !historyOffline" type="button" class="secondary-button" @click="downloadRevision(viewedRevision)">下载此版本</button>
            <button v-if="canWrite" type="button" class="secondary-button" :disabled="busy || historyOffline" :title="historyOffline ? '离线模式不可另存副本，请联网后重试' : undefined" @click="duplicateViewedRevision">另存为副本</button>
            <button v-if="canWrite" type="button" class="primary-button" :disabled="busy || historyOffline" :title="historyOffline ? '离线模式不可恢复，请联网后重试' : undefined" @click="restoreViewedRevision">恢复至此版本</button>
            <button type="button" class="secondary-button" @click="exitHistoricalInspection">返回当前版本</button>
          </div>
        </div>
        <div v-if="error" class="status-banner error" role="alert">{{ error }}</div>
        <div v-if="message" class="status-banner success" role="status">{{ message }}</div>
        <div v-if="!selected" class="empty-state"><h2>选择一个文件开始</h2><p>从左侧文件树打开 Markdown、HTML 或图片。</p></div>
        <div v-else-if="fileIsText" class="document-content" :class="{ 'split-view': currentPanel === 'split' }">
          <div v-if="!selected.previewOnly" v-show="currentPanel === 'source' || currentPanel === 'split'" class="editor-area">
            <SourceEditor
              :key="selected.id + ':' + canWrite + ':' + (viewedRevision?.id ?? 'head')"
              ref="sourceEditor"
              :model-value="viewedRevision && !viewedRevision.isCurrent ? viewedRevisionText : source"
              :language="selected.kind === 1 ? 'markdown' : 'html'"
              :readonly="!canWrite || !!(viewedRevision && !viewedRevision.isCurrent)"
              :compact="isCompact"
              :line-wrapping="isCompact"
              @update:model-value="value => { if (!viewedRevision || viewedRevision.isCurrent) source = value }"
              @scroll="ratio => syncScroll('source', ratio)"
            />
          </div>
          <div
            v-show="selected.previewOnly || currentPanel === 'preview' || currentPanel === 'split'"
            class="preview-area"
            :class="{ 'is-interactive-html': selected.kind === 2 && effectiveHtmlMode === 'interactive' }"
          >
            <div v-if="selected.kind === 2" class="html-preview-bar">
              <div class="html-mode-switch" role="tablist" aria-label="HTML 预览视图">
                <button
                  type="button"
                  role="tab"
                  class="html-mode-tab"
                  :class="{ active: effectiveHtmlMode === 'interactive' }"
                  :aria-selected="effectiveHtmlMode === 'interactive'"
                  :disabled="!htmlInteractiveAllowed || htmlPreviewMetaBusy"
                  @click="setHtmlPreviewMode('interactive')"
                >
                  交互预览
                </button>
                <button
                  type="button"
                  role="tab"
                  class="html-mode-tab"
                  :class="{ active: effectiveHtmlMode === 'annotated' }"
                  :aria-selected="effectiveHtmlMode === 'annotated'"
                  @click="setHtmlPreviewMode('annotated')"
                >
                  文档批注视图
                </button>
              </div>
              <div
                v-if="htmlStatusBanner"
                class="html-preview-status"
                :class="`is-${htmlStatusBanner.tone}`"
                role="status"
              >
                <span>{{ htmlStatusBanner.text }}</span>
                <button
                  v-if="htmlStatusBanner.canRefresh"
                  type="button"
                  class="secondary-button html-status-refresh"
                  :disabled="htmlPreviewMetaBusy"
                  @click="loadHtmlPreviewMeta({ force: true })"
                >
                  {{ htmlPreviewMetaBusy ? '检查中…' : '刷新状态' }}
                </button>
              </div>
            </div>
            <p class="preview-note">
              {{ selected.previewOnly ? '受限资料 · 仅在线预览' : viewedRevision && !viewedRevision.isCurrent ? `预览展示历史快照 v${viewedRevision.revisionNumber}（只读）。` : '预览展示已保存版本；源码更新后请先保存。' }}
            </p>
            <HtmlInteractivePreview
              v-if="selected.kind === 2 && effectiveHtmlMode === 'interactive' && htmlPreviewMeta"
              :workspace-id="workspaceId"
              :node-id="selected.id"
              :revision-id="activeHtmlRevisionId"
              :meta="htmlPreviewMeta"
              :theme="previewTheme"
              :fullscreen="previewFullscreen"
              @fallback-to-annotated="onHtmlInteractiveFallback"
              @error="msg => { htmlPreviewMetaError = msg }"
            />
            <iframe
              v-else
              :key="isDesktopShell() ? desktopPreviewHtml : selectedPreview"
              ref="previewFrame"
              :src="isDesktopShell() ? undefined : selectedPreview"
              :srcdoc="isDesktopShell() ? desktopPreviewHtml : undefined"
              title="文档预览"
              :sandbox="PREVIEW_SANDBOX"
              @load="onPreviewLoad"
            />
          </div>
        </div>
        <div v-else-if="selected.kind === 3" class="image-area">
          <img v-if="selectedImage" :src="selectedImage" :alt="selected.name" @error="onImageError" />
          <p v-else class="form-hint">图片暂时无法加载：该空间未固定为离线空间，或本机缓存缺少这张图片。</p>
        </div>
        <div v-else-if="selected.kind === 4" class="empty-state asset-detail-card" style="text-align: left; max-width: 720px;">
          <p class="eyebrow">只读资源</p>
          <h2>{{ selected.name }}</h2>
          <p class="asset-detail-meta">版本 {{ fileTag || '—' }} · {{ assetExtension.toUpperCase() }}</p>
          <p v-if="selected.description" class="asset-detail-desc">{{ selected.description }}</p>
          <p v-if="selected.tags.length" class="asset-detail-tags">标签：{{ selected.tags.join('、') }}</p>
          <p v-if="selected.previewOnly && assetIsAttachment">该受限附件暂不支持在线预览。</p>
          <template v-else-if="assetIsAttachment">
            <p>仅可下载，不提供在线查看。</p>
            <p v-if="assetIsArchivedOrDesign" style="color: #8a1f1f;">未做安全扫描，请确认来源。</p>
            <p class="asset-detail-hint">单个附件不超过 100 MiB。</p>
          </template>
          <template v-else-if="assetIsViewableDocument">
            <div class="asset-detail-actions">
              <button type="button" class="primary-button" @click="openViewer">打开 PDF 查看器 ↗</button>
            </div>
          </template>
          <template v-else-if="assetIsMedia">
            <template v-if="!mediaFailed">
              <video v-if="assetExtension === 'mp4'" class="asset-media-player" :src="selectedMediaUrl" controls :controlslist="selected.previewOnly ? 'nodownload' : undefined" playsinline preload="metadata" style="max-width: 100%;" @error="mediaFailed = true"></video>
              <audio v-else class="asset-media-player asset-audio-player" :src="selectedMediaUrl" controls :controlslist="selected.previewOnly ? 'nodownload' : undefined" preload="metadata" @error="mediaFailed = true"></audio>
              <p v-if="!selected.previewOnly" class="asset-detail-hint">若编码不受支持，请下载原文件。</p>
            </template>
            <p v-else-if="selected.previewOnly" class="form-hint">当前浏览器无法播放此受限媒体。</p>
            <template v-else>
              <p class="status-banner error" role="alert">当前浏览器无法播放该媒体文件，已降级为下载。</p>
              <p class="asset-detail-hint">可下载原文件后用本地播放器打开，或检查文件编码。</p>
            </template>
          </template>
          <p v-if="!selected.previewOnly" class="asset-download-row"><button v-if="shell" type="button" class="asset-download-link" @click="downloadSelectedAsset">下载原文件</button><a v-else class="asset-download-link" :href="selectedAssetUrl" :download="selected.name" rel="noopener noreferrer">下载原文件</a></p>
        </div>
        <div v-else class="empty-state"><p>选择一个文档或图片。</p></div>
        <MobileEditorToolbar
          v-if="isCompact && selected && !selected.previewOnly && fileIsText && currentPanel === 'source' && canWrite && !(viewedRevision && !viewedRevision.isCurrent)"
          :language="selected.kind === 1 ? 'markdown' : 'html'"
          :disabled="busy"
          @action="runMobileEditorAction"
        />
        <div
          v-if="isCompact && selected && !selected.previewOnly && fileIsText && currentPanel !== 'source' && !previewFullscreen"
          class="mobile-mode-dock"
          role="tablist"
          aria-label="文档模式"
        >
          <button
            type="button"
            role="tab"
            :aria-selected="true"
            class="mobile-mode-dock-btn active"
            @click="previewFullscreen = false; currentPanel = 'preview'"
          >
            阅读
          </button>
          <button
            type="button"
            role="tab"
            :aria-selected="false"
            class="mobile-mode-dock-btn"
            @click="previewFullscreen = false; currentPanel = 'source'"
          >
            <span>源码</span>
            <span v-if="dirty" class="mobile-unsaved-dot" aria-label="未保存"></span>
          </button>
        </div>
        <div v-if="showDiscussion && fileIsText" class="discussion-drawer">
          <DiscussionPanel ref="discussionPanel" :workspace-id="workspaceId" :node-id="selected?.id ?? ''"
            :revision="discussionRevision" :compact="isCompact" :can-moderate="canModerate"
            :offline="discussionOffline" :readonly="!!(viewedRevision && !viewedRevision.isCurrent)"
            :interactive-html-mode="selected?.kind === 2 && effectiveHtmlMode === 'interactive'"
            :viewed-revision-id="viewedRevision && !viewedRevision.isCurrent ? viewedRevision.id : null"
            :viewed-revision-number="viewedRevision && !viewedRevision.isCurrent ? viewedRevision.revisionNumber : null"
            :pending-selection="pendingSelection"
            :active-thread-id="activeThreadId" @changed="refreshDiscussionHighlights"
            @clear-selection="pendingSelection = null" @activate="onActivateDiscussionThread"
            @jump-to-current="jumpToCurrentWithThread"
            @request-annotated-view="onRequestAnnotatedView"
            @close="showDiscussion = false" />
        </div>
      </main>
      <main v-if="offlineNow && (area === 'tasks' || area === 'sites')" class="content-pane">
        <p role="status">{{ area === 'tasks' ? '任务和报表需要连接 Cairn 服务端。' : '站点预览、发布和设置需要连接 Cairn 服务端。' }}</p>
      </main>
      <TasksWorkspaceView v-if="area === 'tasks'" v-show="!offlineNow" :me="me" />
      <main v-if="area === 'sites' && !offlineNow" class="content-pane site-pane" :class="{ 'mobile-hidden': sitePanel === 'list' }">
        <template v-if="selectedSite">
          <div class="site-view-header">
            <div class="site-view-title"><p class="eyebrow">站点 / {{ selectedSite.isPublic ? '公开访问' : '仅自己' }}</p><h1>{{ selectedSite.title }}</h1></div>
            <div class="site-view-actions">
              <button class="secondary-button" @click="siteManager?.openFor(siteId)">管理站点</button>
              <button v-if="selectedSite.currentReleaseId" class="secondary-button" @click="openSite">独立打开 ↗</button>
            </div>
          </div>
          <div v-if="siteError" class="status-banner error" role="alert">{{ siteError }}</div>
          <div v-if="selectedSite.currentReleaseId" class="site-preview-shell">
            <div class="site-preview-bar"><span class="site-preview-dot" aria-hidden="true"></span><span>当前发布版本</span><button class="text-button" @click="loadSitePreview">刷新预览</button></div>
            <iframe v-if="!isDesktopShell() && sitePreviewUrl" :key="sitePreviewUrl" :src="sitePreviewUrl" :title="`${selectedSite.title} 站点预览`" sandbox="allow-scripts allow-popups allow-popups-to-escape-sandbox" referrerpolicy="no-referrer" />
            <p v-else-if="isDesktopShell()" class="form-hint">桌面端站点预览请在系统浏览器中打开，点击「独立打开 ↗」。</p>
            <div v-else-if="!siteError" class="empty-state" role="status">正在载入站点预览…</div>
          </div>
          <div v-else class="empty-state"><h2>尚未发布</h2><p>上传 HTML 或 ZIP 包后，这里会显示站点预览。</p><button class="primary-button" @click="siteManager?.openFor(siteId)">上传并发布</button></div>
        </template>
        <div v-else class="empty-state"><h2>选择一个站点</h2><p>左侧显示你有权访问的站点。</p></div>
      </main>
      <PersonalSettings v-if="area === 'settings'" @logout="emit('logout')" />
    </div>

    <MobileTabBar v-if="isCompact" :active="area"
      :hidden="keyboardOpen || previewFullscreen || (area === 'knowledge' && currentPanel === 'source' && !!selected && fileIsText)"
      @navigate="mobileNavigate" @logout="logout" />

    <div v-if="contextMenu" class="tree-context-backdrop" @click="closeTreeMenu()" @contextmenu.prevent="closeTreeMenu()"></div>
    <div v-if="contextMenu" ref="contextMenuElement" class="tree-context-menu" role="menu" tabindex="-1" @keydown="onTreeMenuKeydown" :style="{ left: `${contextMenu.x}px`, top: `${contextMenu.y}px` }">
      <template v-if="canWrite && canHaveChildNodes(contextMenu.node.kind)">
        <div class="tree-context-group" role="group" aria-label="添加子页面">
          <span class="tree-context-heading" aria-hidden="true">添加子页面</span>
          <button role="menuitem" @click="openCreate('markdown', contextMenu.node)">Markdown 文档</button>
          <button role="menuitem" @click="openCreate('html', contextMenu.node)">HTML 文档</button>
        </div>
        <div class="tree-context-group" role="group" aria-label="上传到此页面">
          <span class="tree-context-heading" aria-hidden="true">上传到此页面</span>
          <button role="menuitem" @click="beginTextUpload(contextMenu.node)">上传文档</button>
          <button role="menuitem" @click="beginImageUpload(false, contextMenu.node)">上传图片</button>
          <button role="menuitem" @click="beginAssetUpload(contextMenu.node)">上传文件 / 附件</button>
        </div>
        <span class="tree-context-divider" role="separator"></span>
      </template>
      <button v-if="canShare" role="menuitem" @click="openFileShare(contextMenu.node)">分享…</button>
      <button v-if="canCreateFromDocument(contextMenu.node)" role="menuitem" @click="createFromDocument(contextMenu.node)">从文档建任务</button>
      <button v-if="canWrite" role="menuitem" @click="openRename(contextMenu.node)">重命名</button>
      <button v-if="canWrite" role="menuitem" class="danger" @click="removeNode(contextMenu.node)">删除</button>
    </div>

    <FileShareDialog ref="fileShareDialog" />
    <TaskFormDialog v-if="taskDocument" mode="create" scope="all" :me-id="me.id" :projects="[]" :source="taskDocument"
      @close="taskDocument = null" @saved="taskSavedFromDocument" />

    <ElDialog v-model="conflictOpen" title="桌面同步与冲突" width="min(94vw, 760px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <p class="form-hint">离线读取使用本机缓存；离线保存先写入本机队列，联网后自动写回。冲突需要你选择保留哪一侧。</p>
      <div class="desktop-sync-row">
        <span>{{ offlineNow ? '离线' : '在线' }} · 待同步 {{ pendingOps }} 项 · 未解决冲突 {{ conflictItems.length }} 项</span>
        <button type="button" class="secondary-button" :disabled="syncBusy" @click="syncWorkspaceNow">
          {{ syncBusy ? '同步中…' : '立即同步' }}
        </button>
      </div>
      <section class="desktop-offline-scope" aria-label="离线范围">
        <h3>离线范围</h3>
        <p class="form-hint">勾选的空间会把正文缓存到本机，断网时仍可阅读与编辑；未勾选的空间只能在线访问，代理与内嵌资源也不会使用本地缓存。</p>
        <ul class="offline-scope-list">
          <li v-for="item in syncStatusList" :key="item.id">
            <label>
              <input type="checkbox" :checked="offlineScope.includes(item.id)"
                @change="toggleOfflineScope(item.id, ($event.target as HTMLInputElement).checked)" />
              <span>{{ item.name }}</span>
            </label>
            <span class="offline-scope-actions">
              <small v-if="item.localState === 'revoked'" class="offline-scope-warning">权限已撤销，本地副本仅供导出</small>
              <small v-else-if="!item.offlineAvailable && item.lastVerifiedAt" class="offline-scope-warning">离线副本已过期，请联网校验</small>
              <small v-else-if="item.pendingOps" class="offline-scope-pending">待同步 {{ item.pendingOps }} 项</small>
              <button v-if="item.localState === 'revoked'" type="button" class="secondary-button"
                :disabled="scopeBusy" @click="exportDrafts(item)">导出本地草稿</button>
            </span>
          </li>
          <li v-if="!syncStatusList.length" class="form-hint">尚未同步任何空间。</li>
        </ul>
        <div class="dialog-actions">
          <button type="button" class="secondary-button" :disabled="scopeBusy || !scopeDirty" @click="saveOfflineScope">
            {{ scopeBusy ? '保存中…' : '保存离线范围' }}
          </button>
        </div>
      </section>
      <p v-if="!conflictItems.length" class="form-hint">当前没有未解决的冲突。</p>
      <ul v-else class="conflict-list">
        <li v-for="item in conflictItems" :key="item.id">
          <div class="conflict-head"><strong>{{ conflictLabel(item.kind) }}</strong><code>{{ item.nodeId }}</code></div>
          <p class="form-hint">
            base：{{ item.baseRevisionId ? item.baseRevisionId.slice(0, 8) : '无' }} ·
            本地：{{ item.localSha256 ? item.localSha256.slice(0, 8) : '无' }} ·
            服务器：{{ item.serverRevisionId ? item.serverRevisionId.slice(0, 8) : '无' }}
          </p>
          <label class="conflict-target-name">
            <span>目标文件名（另存副本 / 同名冲突改名）</span>
            <input v-model="conflictNameDrafts[item.id]" maxlength="200"
              :aria-label="`冲突 ${item.nodeId} 的目标文件名`" />
          </label>
          <div class="conflict-actions">
            <button type="button" class="primary-button" @click="openDesktopConflictDiff(item)">对比内容差异</button>
            <button type="button" class="secondary-button" @click="applyConflict(item, 'keep_server')">保留服务器版本</button>
            <button type="button" class="secondary-button"
              @click="applyConflict(item, 'keep_local', item.fileName, conflictNameDrafts[item.id])">覆盖为本地版本</button>
            <button type="button" class="secondary-button"
              @click="openDesktopConflictDiff(item)">另存为副本…</button>
          </div>
        </li>
      </ul>
    </ElDialog>
    <ElDialog v-model="createOpen" title="新建文档" width="min(92vw, 420px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="createResource"><label for="new-name">名称</label><input id="new-name" v-model="createName" autofocus required />
        <p class="form-hint">{{ actionParent ? `将创建在「${actionParent.name}」下。` : '选中文档时会创建为它的子文档。' }}</p><div class="dialog-actions"><button type="button" class="secondary-button" @click="createOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">创建</button></div></form>
    </ElDialog>
    <ElDialog v-model="metadataOpen" title="人工信息" width="min(92vw, 480px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="saveMetadata"><label for="metadata-description">简介</label><textarea id="metadata-description" v-model="metadataDescription" rows="4" maxlength="1000" />
        <label for="metadata-tags">标签</label><input id="metadata-tags" v-model="metadataTags" placeholder="用逗号分隔" />
        <div class="dialog-actions"><button type="button" class="secondary-button" @click="metadataOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">保存</button></div></form>
    </ElDialog>
    <ElDialog v-model="moveOpen" title="重命名" width="min(92vw, 480px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="renameNode">
        <label for="move-name">名称</label><input id="move-name" v-model="moveName" required />
        <p class="form-hint">重命名可能影响文档中的相对链接。</p>
        <p v-if="error" class="form-error" role="alert">{{ error }}</p>
        <div class="dialog-actions"><button type="button" class="secondary-button" @click="moveOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">保存名称</button></div>
      </form>
    </ElDialog>
    <ElDialog v-model="searchOpen" title="搜索知识" width="min(94vw, 720px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }"
      @closed="searchFilterOpen = false">
      <div v-if="isCompact" class="mobile-search-shell">
        <form class="mobile-search-sticky" @submit.prevent="search">
          <input id="search-dialog-query" v-model="searchQuery" type="search" maxlength="100"
            aria-label="搜索关键词" placeholder="名称、简介或正文" />
          <button type="button" class="secondary-button mobile-search-filter-btn"
            :class="{ 'is-active': !!searchTag.trim() }"
            :aria-expanded="searchFilterOpen"
            @click="searchFilterOpen = true">
            筛选<span v-if="searchTag.trim()" class="mobile-search-filter-dot" aria-hidden="true"></span>
          </button>
          <button type="submit" class="primary-button"
            :disabled="busy || (!searchQuery.trim() && !searchTag.trim())">搜索</button>
        </form>
        <div class="mobile-search-scopes" role="tablist" aria-label="资源类型">
          <button v-for="[value, label] in SEARCH_SCOPES" :key="value || 'all'" type="button"
            role="tab" :aria-selected="searchType === value"
            class="mobile-search-scope-chip" :class="{ active: searchType === value }"
            @click="selectSearchScope(value)">{{ label }}</button>
        </div>
        <div v-if="searchTag.trim()" class="mobile-search-active-filters">
          <button type="button" class="mobile-search-active-chip"
            @click="searchTag = ''; if (searchQuery.trim()) void search()">
            标签：{{ searchTag }} ×
          </button>
        </div>
      </div>
      <form v-else class="search-filter-form" @submit.prevent="search">
        <label>关键词<input id="search-dialog-query" v-model="searchQuery" type="search" maxlength="100" placeholder="名称、简介或正文" /></label>
        <label>资源类型<select v-model="searchType"><option value="">全部</option><option value="workspace">工作空间</option>
          <option value="markdown">Markdown</option><option value="html">HTML</option><option value="image">图片</option><option value="asset">文件/附件</option><option value="site">站点</option></select></label>
        <label>标签<input v-model="searchTag" maxlength="40" placeholder="人工或自动标签" /></label>
        <button class="primary-button" :disabled="busy || (!searchQuery.trim() && !searchTag.trim())">筛选</button>
      </form>
      <p v-if="searchError" class="form-error" role="alert">{{ searchError }}</p>
      <p v-if="!searchRan" class="form-hint">输入关键词或标签开始搜索。</p>
      <p v-else-if="searchHits.length === 0" class="form-hint">没有找到当前权限下的匹配资源。</p>
      <div v-else class="search-results"><button v-for="hit in searchHits" :key="`${hit.type}:${hit.siteId ?? hit.fileNodeId ?? hit.workspaceId}`" class="search-hit" @click="openHit(hit)">
        <strong>{{ hit.name }} <span v-if="hit.securityRiskLevel === 'high' || hit.generatedTags.some(isHighRiskTag)" class="security-risk-badge high">高危内容</span></strong><span>{{ hit.siteId ? '站点' : hit.path ?? '工作空间' }}</span>
        <small v-if="hit.description">人工简介：{{ hit.description }}</small><small v-if="hit.humanTags.length">人工标签：{{ hit.humanTags.join('、') }}</small>
        <small v-if="hit.summary">自动摘要：{{ hit.summary }}</small><small v-if="hit.generatedTags.length">自动标签：{{ hit.generatedTags.join('、') }}</small>
      </button></div>
      <BottomSheet
        :open="isCompact && searchOpen && searchFilterOpen"
        title="搜索筛选"
        :z-index="3000"
        :teleport="false"
        @close="searchFilterOpen = false"
      >
        <form class="dialog-form mobile-search-filter-form" @submit.prevent="applySearchFilters">
          <label>标签
            <input v-model="searchTag" maxlength="40" placeholder="人工或自动标签" />
          </label>
          <div class="mobile-sheet-footer-actions">
            <button type="button" class="secondary-button" @click="resetSearchFilters">重置</button>
            <button type="submit" class="primary-button">应用筛选</button>
          </div>
        </form>
      </BottomSheet>
    </ElDialog>

    <BottomSheet :open="mobileSheet === 'account'" title="账户与更多" @close="closeMobileSheet">
      <div class="mobile-actions">
        <RouterLink class="mobile-action" :to="{ name: 'settings' }" @click="closeMobileSheet">
          {{ me.displayName }}
        </RouterLink>
        <button
          v-if="shell"
          type="button"
          class="mobile-action"
          @click="closeMobileSheet(); conflictOpen = true; void refreshDesktopSync()"
        >
          同步状态：{{ offlineNow ? '离线' : '在线' }} · 待同步 {{ pendingOps }}<template v-if="conflictItems.length"> · 冲突 {{ conflictItems.length }}</template><template v-if="currentRevoked"> · 权限已撤销</template><template v-else-if="leaseExpired"> · 离线副本已过期</template>
        </button>
        <a class="mobile-action" href="/welcome">产品指南</a>
        <button type="button" class="mobile-action danger" @click="runAccountLogout">退出登录</button>
      </div>
    </BottomSheet>

    <MobileDocActionsSheet
      :open="mobileSheet === 'document'"
      :can-create-task="canCreateFromDocument(selected)"
      @create-task="createFromDocument(selected)"
      :selected="selected"
      :file-is-text="fileIsText"
      :can-write="canWrite"
      :can-share="canShare"
      :can-edit-metadata="canEditAssetMetadata(selected?.kind)"
      :file-index="fileIndex"
      :index-error="indexError"
      :current-revision-number="currentRevisionNumber"
      :preview-theme="previewTheme"
      :open-thread-count="openThreadCount"
      :is-historical="!!(viewedRevision && !viewedRevision.isCurrent)"
      @close="closeMobileSheet"
      @toggle-theme="runDocumentToggleTheme"
      @fullscreen="runDocumentFullscreen"
      @open-discussion="runDocumentDiscussion"
      @history="runDocumentHistory"
      @reload="runDocumentReload"
      @edit-metadata="runDocumentEditMetadata"
      @search-tag="runDocumentSearchTag"
      @download="runDocumentDownload"
      @share="runDocumentShare"
      @replace-image="runDocumentReplaceImage"
      @copy-image-path="runDocumentCopyImagePath"
      @rename="runDocumentRename"
      @remove="runDocumentRemove"
    />

    <BottomSheet :open="mobileSheet === 'node'" :title="sheetNode?.name ?? '文件操作'" :description="sheetNode?.path" @close="closeMobileSheet">
      <div class="mobile-actions">
        <button type="button" class="mobile-action" @click="runSheetOpenNode">打开</button>
        <button v-if="canCreateFromDocument(sheetNode)" type="button" class="mobile-action" @click="createFromDocument(sheetNode)">从文档建任务</button>
        <button v-if="sheetNode && sheetNode.kind !== 0" type="button" class="mobile-action" @click="runSheetDownloadNode">下载文件</button>
        <button v-if="canShare" type="button" class="mobile-action" @click="runSheetShareNode">分享…</button>
        <template v-if="canWrite && sheetNode && canHaveChildNodes(sheetNode.kind)">
          <button type="button" class="mobile-action" @click="runSheetCreateChild('markdown')">新建 Markdown 子文档</button>
          <button type="button" class="mobile-action" @click="runSheetCreateChild('html')">新建 HTML 子文档</button>
          <button type="button" class="mobile-action" @click="runSheetUploadText">上传文档到此页面</button>
          <button type="button" class="mobile-action" @click="runSheetUploadImage">上传图片到此页面</button>
          <button type="button" class="mobile-action" @click="runSheetUploadAsset">上传文件 / 附件到此页面</button>
        </template>
        <template v-if="canWrite && sheetNode">
          <button type="button" class="mobile-action" @click="runSheetMoveNode">移动到文件夹…</button>
          <button type="button" class="mobile-action" :disabled="!canMoveSheetUp || busy" @click="reorderSheetNode('up')">上移</button>
          <button type="button" class="mobile-action" :disabled="!canMoveSheetDown || busy" @click="reorderSheetNode('down')">下移</button>
        </template>
        <button v-if="canWrite" type="button" class="mobile-action" @click="runSheetRenameNode">重命名</button>
        <button v-if="canWrite" type="button" class="mobile-action danger" @click="runSheetRemoveNode">删除</button>
      </div>
    </BottomSheet>

    <MobileMoveSheet
      :open="mobileSheet === 'move'"
      :workspace-id="workspaceId"
      :root-id="rootId"
      :workspace-name="workspace?.name ?? '工作区'"
      :moving-node="moveTargetNode"
      :busy="busy"
      @close="closeMobileSheet"
      @select="confirmMobileMove"
    />

    <BottomSheet :open="mobileSheet === 'site'" :title="selectedSite?.title ?? '站点'" :description="selectedSite?.isPublic ? '已发布 · 公开访问' : '仅自己'" @close="closeMobileSheet">
      <div class="mobile-actions">
        <button type="button" class="mobile-action" @click="runSiteManage">管理站点</button>
        <button v-if="selectedSite?.currentReleaseId" type="button" class="mobile-action" @click="runSiteOpen">独立打开 ↗</button>
        <button v-if="selectedSite?.currentReleaseId" type="button" class="mobile-action" @click="runSiteRefresh">刷新预览</button>
        <button v-else type="button" class="mobile-action" @click="runSiteManage">上传并发布</button>
      </div>
    </BottomSheet>

    <MobileSelectionBar
      v-if="isCompact && area === 'knowledge' && commentPopoverMode === 'prompt' && floatingSelection && currentPanel === 'preview' && !showDiscussion && !(viewedRevision && !viewedRevision.isCurrent)"
      :quote="floatingSelection.quote"
      :disabled="floatingBusy"
      @annotate="annotateMobileSelection"
      @dismiss="cancelInlineComment"
    />

    <SelectionCommentPopover
      v-if="!isCompact"
      :mode="commentPopoverMode"
      :selection="floatingSelection"
      :busy="floatingBusy"
      :error="floatingError"
      @start-compose="startInlineComment"
      @submit="submitInlineComment"
      @cancel="cancelInlineComment"
    />
    <ThreadHoverPreview
      v-if="!isCompact"
      :thread="hoveredThread?.thread ?? null"
      :rect="hoveredThread?.rect ?? null"
      @mouseenter="cancelHoverHide"
      @mouseleave="scheduleHoverHide"
      @open-panel="openThreadFromHover"
    />
    <PreviewContentViewer :open="!!contentViewer" :payload="contentViewer" @close="contentViewer = null" />
    <HistoryDrawer
      :open="historyOpen && !!selected && selected.kind !== 0"
      :workspace-id="workspaceId"
      :node="selected"
      :current-tag="fileTag"
      :can-write="canWrite"
      :theme="previewTheme"
      :wide="previewWide"
      :compact="isCompact"
      :offline="historyOffline"
      :initial-rev-id="historyInitialRevId"
      :initial-compare-id="historyInitialCompareId"
      :viewed-revision-id="viewedRevision?.id ?? null"
      @close="closeHistory"
      @inspect="inspectRevision"
      @restored="onHistoryRestored"
      @duplicated="onHistoryDuplicated"
      @selection-change="onHistorySelectionChange"
    />
    <ConflictDiffDialog
      v-if="selected && fileIsText"
      :open="saveConflictOpen"
      :file-name="selected.name"
      :language="selected.kind === 2 ? 'html' : 'markdown'"
      :server-content="saveConflictTarget?.content ?? ''"
      :local-content="source"
      :loading="saveConflictLoading"
      :busy="saveConflictBusy"
      :resolution-disabled="!saveConflictTarget"
      :error="saveConflictError"
      :compact="isCompact"
      @close="closeSaveConflictDialog"
      @reload-server="reloadFromConflictDialog"
      @overwrite-local="overwriteFromConflictDialog"
    />
    <ConflictDiffDialog
      v-if="shell"
      :open="desktopConflictOpen"
      :title="`同步冲突内容对比：${desktopConflictData?.fileName || desktopConflictItem?.nodeId || ''}`"
      :file-name="desktopConflictData?.fileName || desktopConflictItem?.nodeId || '冲突文档'"
      :language="desktopConflictData?.kind === 2 ? 'html' : 'markdown'"
      :base-content="desktopConflictData?.baseText ?? null"
      :server-content="desktopConflictData?.serverText ?? ''"
      :local-content="desktopConflictData?.localText ?? ''"
      base-label="共同基线"
      server-label="服务器版本"
      local-label="本地冲突版本"
      :loading="desktopConflictLoading"
      :busy="desktopConflictBusy"
      :error="desktopConflictError || (desktopConflictData && desktopConflictData.serverText === null ? '暂未获取服务器正文（可能处于离线状态或远端已删除），可先对比基线与本地修改或另存为副本。' : '')"
      :compact="isCompact"
      :default-target-name="defaultConflictCopyName(desktopConflictData?.fileName ?? desktopConflictItem?.fileName ?? null, desktopConflictItem?.nodeId ?? '')"
      :destinations="desktopConflictData?.destinations ?? []"
      :destination-required="desktopConflictData ? desktopConflictData.parentAvailable === false : false"
      :default-destination-id="desktopConflictData?.parentAvailable === false
        ? desktopConflictData?.destinations?.[0]?.nodeId ?? null
        : desktopConflictData?.parentId ?? null"
      allow-save-copy
      close-label="暂不处理"
      reload-label="保留服务器版本"
      save-copy-label="另存为副本"
      overwrite-label="覆盖为本地版本"
      @close="desktopConflictOpen = false"
      @reload-server="resolveDesktopConflictDiff('keep_server')"
      @save-copy="(name, parentId) => resolveDesktopConflictDiff('save_copy', name, parentId)"
      @overwrite-local="name => resolveDesktopConflictDiff('keep_local', name)"
    />
    <UnsyncedGuardDialog
      v-if="shell"
      :open="logoutGuard.open.value"
      title="尚有未同步的离线修改"
      action-label="退出登录"
      :summary="logoutGuard.summary.value"
      :busy="logoutGuard.busy.value"
      :error="logoutGuard.error.value"
      @cancel="logoutGuard.cancel"
      @export-and-continue="logoutGuard.exportAndContinue"
      @discard-and-continue="logoutGuard.discardAndContinue"
    />
  </div>
</template>
