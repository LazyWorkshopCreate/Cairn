/**
 * Serializes Workbench route applications so rapid `A -> B` navigation never drops `B` and a
 * superseded `A` can never write selection, body or URL state after `B` started.
 *
 * Each `apply` bumps a monotonic generation and stores only the latest task. While a task runs,
 * later applications are queued (not discarded); the newest one re-runs after the running task
 * observes that its generation is stale and returns early (SOL-R2-04).
 */
export type RouteApplyTask = (generation: number) => Promise<void>

/**
 * Runs a queued navigation only while the owning route generation is still current. A superseded
 * `apply` must never rewrite selection or the URL after navigation B started (SOL-R3-05).
 */
export function guardedRouteWrite(
  isStale: (() => boolean) | undefined,
  write: () => Promise<unknown>,
): Promise<unknown> {
  if (isStale?.()) return Promise.resolve()
  return write()
}

/** The canonical path a route writer must use after an open: a path-reuse retry wins over the hint. */
export function resolvedRoutePath(
  outcome: { opened: boolean; path?: string },
  requested: string,
): string {
  return outcome.opened && outcome.path ? outcome.path : requested
}

export class RouteApplicationQueue {
  private generation = 0
  private running = false
  private queued: { task: RouteApplyTask; generation: number } | null = null

  /** Current generation: async results from any older generation must be discarded. */
  current(): number {
    return this.generation
  }

  isCurrent(generation: number): boolean {
    return generation === this.generation
  }

  invalidate(): void {
    this.generation++
    this.queued = null
  }

  /** Latest route generation that still needs to run, for diagnostics/tests. */
  hasPending(): boolean {
    return this.queued !== null || this.running
  }

  async apply(task: RouteApplyTask): Promise<void> {
    const generation = ++this.generation
    this.queued = { task, generation }
    if (this.running) return
    this.running = true
    try {
      while (this.queued) {
        const entry = this.queued
        this.queued = null
        try {
          await entry.task(entry.generation)
        } catch {
          // Route application surfaces its own errors; a failure must not wedge the queue.
        }
      }
    } finally {
      this.running = false
    }
  }
}
