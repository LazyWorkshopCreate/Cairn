/**
 * 工作台异步请求的代次守卫（SOL-R1-22）。
 *
 * 切换工作空间、重建文件树或组件卸载时，在途响应必须整体失效：
 * - 树懒加载用 workspaceId + generation 双重校验，旧空间的响应不能写回当前缓存；
 * - 预览图片刷新用 AbortController 取消在途请求，已被取代的批次不得回写新视图。
 */

export interface TreeFetchToken {
  workspaceId: string
  generation: number
}

export class TreeGenerationGuard {
  private workspaceId = ''
  private generation = 0

  setWorkspace(workspaceId: string): void {
    if (workspaceId === this.workspaceId) return
    this.workspaceId = workspaceId
    this.generation += 1
  }

  invalidate(): void {
    this.generation += 1
  }

  token(): TreeFetchToken {
    return { workspaceId: this.workspaceId, generation: this.generation }
  }

  isCurrent(token: TreeFetchToken): boolean {
    return token.generation === this.generation && token.workspaceId === this.workspaceId
  }
}

export interface RefreshTicket {
  signal: AbortSignal
  generation: number
}

export class AbortableGeneration {
  private controller: AbortController | null = null
  private generation = 0

  begin(): RefreshTicket {
    this.controller?.abort()
    this.controller = new AbortController()
    this.generation += 1
    return { signal: this.controller.signal, generation: this.generation }
  }

  isCurrent(generation: number): boolean {
    return generation === this.generation
  }

  cancel(): void {
    this.controller?.abort()
    this.controller = null
    this.generation += 1
  }
}
