import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { DiscussionList, DiscussionThread } from './discussions'

const mocks = vi.hoisted(() => ({ listDiscussions: vi.fn(), createDiscussion: vi.fn() }))

vi.mock('./discussions', async importOriginal => ({
  ...await importOriginal<typeof import('./discussions')>(),
  listDiscussions: mocks.listDiscussions,
  createDiscussion: mocks.createDiscussion,
}))

import DiscussionPanel from './DiscussionPanel.vue'

function thread(): DiscussionThread {
  return {
    id: 'thread-1',
    state: 'open',
    anchorState: 'anchored',
    anchorKind: 1,
    sourceRevisionId: 'rev-1',
    version: 1,
    createdAt: '2026-12-01T08:00:00Z',
    lastActivityAt: '2026-12-01T08:00:00Z',
    anchor: { kind: 'none', exact: null, start: null, end: null, blockKey: null },
    resolvedStart: null,
    resolvedEnd: null,
    resolvedBlockKey: null,
    resolvedBlockStart: null,
    quoteExcerpt: '被讨论的段落',
    commentCount: 1,
    comments: [{
      id: 'comment-1',
      authorDisplayName: '同事',
      isOwn: true,
      body: '第一条评论',
      deleted: false,
      createdAt: '2026-12-01T08:00:00Z',
      version: 1,
    }],
  }
}

async function flushUi(rounds = 5): Promise<void> {
  for (let index = 0; index < rounds; index += 1) {
    await nextTick()
    await Promise.resolve()
  }
}

describe('DiscussionPanel thread card keyboard scoping', () => {
  let app: App<Element> | null = null
  let host: HTMLElement | null = null

  beforeEach(() => {
    mocks.listDiscussions.mockReset()
    mocks.createDiscussion.mockReset()
    const list: DiscussionList = {
      revisionId: 'rev-1',
      items: [thread()],
      nextCursor: null,
      unresolvedCount: 1,
      orphanedCount: 0,
      partial: false,
    }
    mocks.listDiscussions.mockResolvedValue(list)
  })

  afterEach(() => {
    app?.unmount()
    app = null
    host?.remove()
    host = null
    document.body.replaceChildren()
  })

  async function mount() {
    host = document.createElement('div')
    document.body.append(host)
    const activated: string[] = []
    app = createApp({
      render: () => h(DiscussionPanel, {
        workspaceId: 'ws-1',
        nodeId: 'node-1',
        revision: 'rev-1',
        compact: false,
        canModerate: false,
        offline: false,
        pendingSelection: null,
        activeThreadId: null,
        onActivate: (id: string) => activated.push(id),
      }),
    })
    app.mount(host)
    await flushUi()
    const card = host.querySelector<HTMLElement>('.discussion-thread')
    expect(card).not.toBeNull()
    return { card: card!, activated }
  }

  it.each(['success', 'error'])('ignores a late filter %s even if transport did not cancel', async outcome => {
    await mount()
    let finish!: () => void
    mocks.listDiscussions.mockImplementationOnce(() => new Promise((resolve, reject) => {
      finish = () => outcome === 'success' ? resolve({ items: [], unresolvedCount: 0, orphanedCount: 0 })
        : reject(new Error('过期的错误'))
    }))
    const tabs = host!.querySelectorAll<HTMLButtonElement>('[role="tab"]')
    tabs[1].click()
    await flushUi()
    const pending = mocks.listDiscussions.mock.calls.at(-1)![4].signal
    tabs[0].click()
    await flushUi()
    expect(pending.aborted).toBe(true)
    finish()
    await flushUi()
    expect(host!.textContent).toContain('第一条评论')
    expect(host!.textContent).not.toContain('过期的错误')
  })

  it('retains an unsent comment on error and refreshes only once after a successful retry', async () => {
    await mount()
    const input = host!.querySelector<HTMLTextAreaElement>('[aria-label="新建讨论"]')!
    const send = host!.querySelector<HTMLButtonElement>('.discussion-composer .primary-button')!
    input.value = '记得带上地图'
    input.dispatchEvent(new Event('input'))
    await nextTick()
    mocks.createDiscussion.mockRejectedValueOnce(new Error('稍后重试'))
    send.click()
    await flushUi()
    expect(input.value).toBe('记得带上地图')
    expect(mocks.listDiscussions).toHaveBeenCalledTimes(1)
    mocks.createDiscussion.mockResolvedValueOnce(thread())
    send.click()
    await flushUi()
    expect(input.value).toBe('')
    expect(mocks.listDiscussions).toHaveBeenCalledTimes(2)
  })

  it('activates the thread card when the card itself receives Enter or Space', async () => {
    const { card, activated } = await mount()
    card.focus()

    const enter = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })
    card.dispatchEvent(enter)
    expect(enter.defaultPrevented).toBe(true)
    expect(activated).toEqual(['thread-1'])

    const space = new KeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true })
    card.dispatchEvent(space)
    expect(space.defaultPrevented).toBe(true)
    expect(activated).toEqual(['thread-1', 'thread-1'])
  })

  it('lets Space type normally inside the nested reply textarea without activating the card', async () => {
    const { card, activated } = await mount()
    const replyButton = Array.from(card.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '回复')!
    replyButton.click()
    await nextTick()

    const textarea = card.querySelector<HTMLTextAreaElement>('textarea[aria-label="回复内容"]')!
    expect(textarea).not.toBeNull()
    textarea.focus()

    const space = new KeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true })
    textarea.dispatchEvent(space)
    expect(space.defaultPrevented).toBe(false)
    expect(activated).toEqual([])
  })

  it('does not hijack Enter or Space on nested action buttons', async () => {
    const { card, activated } = await mount()
    const replyButton = Array.from(card.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '回复')!
    replyButton.click()
    await nextTick()

    const cancelButton = Array.from(card.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '取消')!
    cancelButton.focus()

    for (const key of ['Enter', ' ']) {
      const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true })
      cancelButton.dispatchEvent(event)
      expect(event.defaultPrevented).toBe(false)
    }
    expect(activated).toEqual([])
  })
})
