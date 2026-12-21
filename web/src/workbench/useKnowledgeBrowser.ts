import { computed, onScopeDispose, reactive, ref, shallowRef, watch, type Ref } from 'vue'
import type { FileNode } from '../api'
import { errorText } from '../desktop/errors'
import { containingLevel, type FileLevels, type FileLocation } from './fileLevels'
import { readManifestFiles, type SummaryNode } from './fileManifest'
import { AbortableGeneration } from './requestGuards'

export type BrowseMode = 'tree' | 'summary'
export const BROWSE_PREFERENCE = 'cairn.knowledge.browseMode.v1'

export function readBrowseMode(): BrowseMode {
  try {
    return localStorage.getItem(BROWSE_PREFERENCE) === 'summary' ? 'summary' : 'tree'
  } catch {
    return 'tree'
  }
}

export function useKnowledgeBrowser(
  levels: FileLevels,
  selected: Ref<FileNode | null>,
  visible: Readonly<Ref<boolean>>,
  offline: Readonly<Ref<boolean>> = ref(false),
) {
  const mode = ref<BrowseMode>(readBrowseMode())
  const notice = ref('')
  const summary = computed(() => mode.value === 'summary')
  const active = computed(() => visible.value && summary.value)
  const location = ref<FileLocation | null>(null)
  const rows = shallowRef<SummaryNode[]>([])
  const all = ref(false)
  const stale = ref(false)
  const manifest = new AbortableGeneration()
  let snapshot: SummaryNode[] | undefined
  const filter = ref('')
  const loading = ref(false)
  const failure = ref('')
  const parentFailure = ref('')
  let failedParentOpen: ((node: FileNode) => void) | undefined
  const reveal = ref(0)
  const title = computed(() => all.value ? '全部文件' : location.value?.path.split('/').pop() || '根目录')
  const scopes = computed(() => {
    // 左侧仅列快捷入口，其余分支仍可从分页的根目录逐级进入。
    const entries: FileLocation[] = levels.roots.value.filter(row => !row.isLeaf || row.kind === 0).slice(0, 40)
    if (location.value && !entries.some(row => row.id === location.value?.id)) entries.unshift(location.value)
    return entries
  })
  const filtered = computed(() => {
    const term = filter.value.trim().toLowerCase()
    return term ? rows.value.filter(row => row.name.toLowerCase().includes(term)) : rows.value
  })
  const hidden = computed(() => {
    if (!selected.value || loading.value || stale.value || !!failure.value) return false
    if (selected.value.kind === 0) return all.value || location.value?.id !== selected.value.id
    return !filtered.value.some(row => row.id === selected.value?.id)
  })

  let request = 0
  let lastSelection: FileLocation | null = null
  let loaded = false

  function choose(next: BrowseMode) {
    if (next === mode.value) return
    mode.value = next
    try {
      localStorage.setItem(BROWSE_PREFERENCE, next)
      notice.value = ''
    } catch {
      notice.value = '本次已切换，无法记住浏览方式'
    }
  }

  function cancel() {
    if (all.value && loading.value) stale.value = true
    manifest.cancel()
    request++
    loading.value = false
  }

  function invalidate(reset = false) {
    cancel()
    loaded = false
    rows.value = []
    failure.value = ''
    parentFailure.value = ''
    failedParentOpen = undefined
    if (reset) {
      all.value = false
      snapshot = undefined
      stale.value = false
      notice.value = ''
      location.value = null
      filter.value = ''
      lastSelection = null
    }
  }

  async function load() {
    if (!active.value || all.value) return
    const seq = ++request
    loading.value = true
    failure.value = ''
    parentFailure.value = ''
    failedParentOpen = undefined
    try {
      const result = await levels.read(location.value)
      if (seq !== request || !result) return
      rows.value = result
      loaded = true
      const here = location.value
      if (here && here.kind === undefined) {
        void levels.resolve(here).then(parent => {
          if (parent && location.value === here) here.kind = parent.kind
        }).catch(() => {
          // 可选入口暂时隐藏。保留已读列表，用户点「返回上一级」时可重新获取父级。
        })
      }
    } catch (cause) {
      if (seq === request) failure.value = errorText(cause)
    } finally {
      if (seq === request) loading.value = false
    }
  }

  async function showAll(reload = false) {
    if (!active.value || offline.value || (all.value && loading.value)) return
    if (all.value && loaded && !reload) return
    if (!all.value) filter.value = ''
    invalidate()
    all.value = true
    stale.value = false
    const workspace = levels.workspace()
    const { generation, signal } = manifest.begin()
    const isCurrent = () => manifest.isCurrent(generation) && workspace === levels.workspace()
      && active.value && all.value && !offline.value
    if (reload) snapshot = undefined
    loading.value = true
    try {
      const files = snapshot ?? await readManifestFiles(workspace, signal)
      if (!isCurrent()) return
      snapshot = files
      rows.value = files
      loaded = true
      reveal.value++
    } catch (cause) {
      if (isCurrent()) failure.value = errorText(cause, '读取文件清单失败。')
    } finally {
      if (isCurrent()) loading.value = false
    }
  }

  function retry() {
    if (all.value) void showAll(true)
    else void load()
  }

  function enter(next: FileLocation | null) {
    if (all.value || next?.id !== location.value?.id || next?.path !== location.value?.path) {
      invalidate()
      all.value = false
      stale.value = false
      filter.value = ''
      location.value = next && { id: next.id, path: next.path, kind: next.kind ?? levels.lookup(next.id)?.kind }
    }
    if (!loaded) void load()
  }

  function locate() {
    const node = selected.value
    if (!node) return
    filter.value = ''
    const target = node.kind === 0 ? node : containingLevel(node)
    if (node.kind === 0 || !all.value || !rows.value.some(row => row.id === node.id)) enter(target)
    reveal.value++
  }

  async function parent(open?: (node: FileNode) => void) {
    const here = location.value
    if (!here) return
    const seq = request
    parentFailure.value = ''
    failedParentOpen = undefined
    try {
      const node = await levels.resolve(here)
      if (!node || request !== seq) return
      if (!open) enter(containingLevel(node))
      else if (node.kind !== 0) open(node)
    } catch (cause) {
      if (seq === request) {
        parentFailure.value = errorText(cause)
        failedParentOpen = open
      }
    }
  }

  function retryParent() {
    const open = failedParentOpen
    void parent(open)
  }

  function clearParentFailure() {
    parentFailure.value = ''
    failedParentOpen = undefined
  }

  function refresh(reset = false) {
    snapshot = undefined
    if (all.value && !reset) {
      cancel()
      loaded = false
      failure.value = ''
      parentFailure.value = ''
      failedParentOpen = undefined
      stale.value = true
      return
    }
    invalidate(reset)
    if (all.value) stale.value = true
    else void load()
  }

  watch(offline, value => {
    snapshot = undefined
    if (value && all.value) {
      notice.value = '已离线，返回本机缓存的目录。'
      enter(selected.value ? containingLevel(selected.value) : null)
    } else if (!value && notice.value.startsWith('已离线')) notice.value = ''
  })

  function relocate(node: FileNode, path: string) {
    const here = location.value
    if (here && (here.id === node.id || here.path.startsWith(node.path + '/'))) {
      location.value = { ...here, path: path + here.path.slice(node.path.length) }
    }
  }

  function remove(node: FileNode) {
    const here = location.value
    if (here && (here.id === node.id || here.path.startsWith(node.path + '/'))) {
      location.value = containingLevel(node)
      filter.value = ''
    }
  }

  // 只跟踪已成功打开的节点。隐藏正文、过滤列表、取消确认均不重置浏览位置。
  watch([active, () => selected.value?.id, () => selected.value?.path], ([enabled]) => {
    if (!enabled) { cancel(); return }
    const node = selected.value
    if (node && (node.id !== lastSelection?.id || node.path !== lastSelection.path)) {
      const here = node.kind === 0 ? node : containingLevel(node)
      lastSelection = { id: node.id, path: node.path }
      if (all.value && (stale.value || loading.value || rows.value.some(row => row.id === node.id))) {
        if (filtered.value.some(row => row.id === node.id)) reveal.value++
        return
      }
      const changed = here?.id !== location.value?.id || here?.path !== location.value?.path
      enter(here)
      if (changed || !filter.value || filtered.value.some(row => row.id === node.id)) reveal.value++
    } else if (!loaded) void load()
  }, { immediate: true })
  onScopeDispose(cancel)

  return reactive({
    mode, summary, notice, choose, location, scopes, title, enter, parent,
    filter, filtered, loading, failure, parentFailure, retryParent, clearParentFailure,
    hidden, reveal, locate, refresh, relocate, remove, retry,
    all, stale, showAll, clear: () => invalidate(true),
  })
}

export type KnowledgeBrowser = ReturnType<typeof useKnowledgeBrowser>
