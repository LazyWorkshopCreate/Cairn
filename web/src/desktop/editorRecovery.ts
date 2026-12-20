import { invoke } from '@tauri-apps/api/core'

export interface EditorBuffer {
  filePath: string
  content: string
  etag: string
}

interface EditorBufferWrite {
  instanceId: string
  workspaceId: string
  nodeId: string
  buffer: EditorBuffer | null
}

const queued = new Map<string, EditorBufferWrite>()
let writing: Promise<void> | undefined

export function storeDesktopEdit(item: EditorBufferWrite) {
  queued.set(JSON.stringify([item.instanceId, item.workspaceId, item.nodeId]), item)
  return flushEditorBuffers()
}

export function flushEditorBuffers(): Promise<void> {
  if (!writing && queued.size) {
    writing = (async () => {
      for (const [key, item] of queued) {
        await invoke('store_editor_buffer', { ...item })
        if (queued.get(key) === item) queued.delete(key)
        else {
          const newest = queued.get(key)!
          queued.delete(key)
          queued.set(key, newest)
        }
      }
    })().finally(() => { writing = undefined })
  }
  return writing ?? Promise.resolve()
}

export function recoverDesktopEdit(workspaceId: string, nodeId: string): Promise<EditorBuffer | null> {
  return invoke('read_editor_buffer', { workspaceId, nodeId })
}
