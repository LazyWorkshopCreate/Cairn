import { createApp, defineComponent, h, nextTick } from 'vue'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { FileNode } from '../api'
import MobileDocActionsSheet from './MobileDocActionsSheet.vue'
import MobileEditorToolbar, { type EditorToolbarAction } from './MobileEditorToolbar.vue'
import { createFileLevels } from '../workbench/fileLevels'
import BrowseModeMenu from '../workbench/BrowseModeMenu.vue'
import MobileMoveSheet from './MobileMoveSheet.vue'

function jsonResponse(data: unknown, status = 200): Response {
  return new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function readLocalCss(relPath: string): string {
  return readFileSync(fileURLToPath(new URL(relPath, import.meta.url)), 'utf8')
}

describe('MS1 mobile reading, editing, and folder move components', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    document.body.innerHTML = ''
    document.body.style.overflow = ''
  })

  it('puts edit actions in the compact header and leaves the reading surface unobstructed', () => {
    const mobileCss = readLocalCss('./mobile.css')
    expect(mobileCss).toContain('.file-index-panel { display: none; }')
    expect(mobileCss).toContain('.mobile-document-title')
    expect(mobileCss).toContain('.mobile-edit-start')
    expect(mobileCss).toContain('.mobile-edit-save')
    expect(mobileCss).not.toContain('.mobile-mode-dock')
    expect(mobileCss).toContain('.mobile-fullscreen-exit')
  })

  it('renders Markdown and HTML shortcuts in MobileEditorToolbar and emits actions', async () => {
    const actions: EditorToolbarAction[] = []
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(MobileEditorToolbar, {
              language: 'markdown',
              onAction: (kind: EditorToolbarAction) => actions.push(kind),
            })
        },
      }),
    )
    app.mount(mount)
    await nextTick()

    const buttons = [...mount.querySelectorAll<HTMLButtonElement>('.mobile-editor-toolbar-btn')]
    expect(buttons.map(b => b.textContent?.trim())).toEqual(['H2', 'B', 'I', '</>', '• 列表', '链接', '∑ 公式', '撤销', '重做'])
    buttons[0].click()
    buttons[7].click()
    expect(actions).toEqual(['h2', 'undo'])
    app.unmount()

    const htmlMount = document.createElement('div')
    document.body.appendChild(htmlMount)
    const htmlApp = createApp(
      defineComponent({
        setup() {
          return () =>
            h(MobileEditorToolbar, {
              language: 'html',
              onAction: (kind: EditorToolbarAction) => actions.push(kind),
            })
        },
      }),
    )
    htmlApp.mount(htmlMount)
    await nextTick()
    const htmlBtns = [...htmlMount.querySelectorAll<HTMLButtonElement>('.mobile-editor-toolbar-btn')]
    expect(htmlBtns.map(b => b.textContent?.trim())).toEqual(['<h2>', '<strong>', '<code>', '撤销', '重做'])
    htmlApp.unmount()
  })

  it('renders AI summary, tags, and secondary doc actions inside MobileDocActionsSheet', async () => {
    const events: string[] = []
    const selectedNode: FileNode = {
      id: 'n1',
      parentId: 'root',
      name: '设计规范.md',
      path: '设计规范.md',
      kind: 1,
      currentRevisionId: null,
      treeVersion: 2,
      description: '移动端设计文档',
      tags: ['mobile'],
      isLeaf: true,
    }
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(MobileDocActionsSheet, {
              open: true,
              selected: selectedNode,
              fileIsText: true,
              canWrite: true,
              canShare: true,
              canEditMetadata: true,
              fileIndex: {
                revisionId: 'r1',
                textIndexed: true,
                generationState: 'complete',
                summary: '总结了移动端单屏导航规范',
                tags: ['design', 'mobile'],
                model: 'gpt-test',
              },
              indexError: '',
              currentRevisionNumber: 4,
              previewTheme: 'light',
              openThreadCount: 3,
              isHistorical: false,
              onClose: () => events.push('close'),
              onToggleTheme: () => events.push('toggle-theme'),
              onFullscreen: () => events.push('fullscreen'),
              onOpenDiscussion: () => events.push('open-discussion'),
              onHistory: () => events.push('history'),
              onEditMetadata: () => events.push('edit-metadata'),
              onSearchTag: (tag: string) => events.push(`tag:${tag}`),
            }, {
              browse: () => h(BrowseModeMenu, {
                mode: 'tree', inline: true, onChoose: mode => events.push(mode),
              }),
            })
        },
      }),
    )
    app.mount(mount)
    await nextTick()

    const sheet = document.body.querySelector<HTMLElement>('.mobile-sheet')
    expect(sheet?.textContent).toContain('总结了移动端单屏导航规范')
    expect(sheet?.textContent).toContain('移动端设计文档')
    expect(sheet?.textContent).toContain('讨论与批注 (3)')
    expect(sheet?.textContent).toContain('历史版本 (v4)')
    expect(sheet?.textContent).toContain('切换预览主题：当前浅色')

    const trigger = sheet!.querySelector<HTMLButtonElement>('[aria-label^="浏览方式"]')!
    trigger.click()
    await nextTick()
    await nextTick()
    const choices = sheet!.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]')
    expect(choices[0].getAttribute('aria-checked')).toBe('true')
    expect(document.activeElement).toBe(choices[0])
    choices[0].dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'ArrowDown' }))
    expect(document.activeElement).toBe(choices[1])
    choices[1].dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Escape' }))
    await nextTick()
    expect(document.activeElement).toBe(trigger)
    expect(events).toEqual([])
    trigger.click()
    await nextTick()
    sheet!.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]')[1].click()
    await nextTick()
    expect(events).toEqual(['summary'])
    events.length = 0

    sheet?.querySelector<HTMLButtonElement>('.mobile-doc-tag')?.click()
    const btns = [...(sheet?.querySelectorAll<HTMLButtonElement>('.mobile-action') ?? [])]
    btns.find(b => b.textContent?.includes('切换预览主题'))?.click()
    btns.find(b => b.textContent?.includes('讨论与批注'))?.click()
    expect(events).toEqual(['tag:design', 'toggle-theme', 'open-discussion'])
    app.unmount()
  })

  it('drills down folders in MobileMoveSheet, blocks self/descendant, and emits target folder', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes('parentId=f-target')) {
        return jsonResponse({
          parentId: 'f-target',
          nodes: [
            { id: 'f-sub', parentId: 'f-target', name: 'Sub', kind: 0, treeVersion: 1, description: '', tags: [], hasChildren: false },
          ],
        })
      }
      return jsonResponse({
        parentId: 'root-1',
        nodes: [
          { id: 'f-moving', parentId: 'root-1', name: 'MovingDir', kind: 0, treeVersion: 1, description: '', tags: [], hasChildren: true },
          { id: 'f-target', parentId: 'root-1', name: 'TargetDir', kind: 0, treeVersion: 1, description: '', tags: [], hasChildren: true },
          { id: 'doc-ignored', parentId: 'root-1', name: 'Photo.png', kind: 3, treeVersion: 1, description: '', tags: [], hasChildren: false },
        ],
      })
    })

    const levels = createFileLevels('ws-1')
    const selectedTargets: { parentId: string; parentPath: string }[] = []
    const movingNode: FileNode = {
      id: 'f-moving',
      parentId: 'root-1',
      name: 'MovingDir',
      path: 'MovingDir',
      kind: 0,
      currentRevisionId: null,
      treeVersion: 1,
      description: '',
      tags: [],
      isLeaf: false,
    }
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(MobileMoveSheet, {
              levels,
              open: true,
              workspaceId: 'ws-1',
              rootId: 'root-1',
              workspaceName: '研发空间',
              movingNode,
              onClose: () => {},
              onSelect: (target: { parentId: string; parentPath: string }) => selectedTargets.push(target),
            })
        },
      }),
    )
    app.mount(mount)
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 20))
    await nextTick()

    expect(fetchMock).toHaveBeenCalled()
    const items = [...document.body.querySelectorAll<HTMLButtonElement>('.move-sheet-item')]
    expect(items.map(i => i.querySelector('.move-sheet-name')?.textContent)).toEqual(['MovingDir', 'TargetDir'])
    expect(items[0].disabled).toBe(true)
    expect(items[1].disabled).toBe(false)

    items[1].click()
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 20))
    await nextTick()

    const confirmBtn = document.body.querySelector<HTMLButtonElement>('.move-sheet-confirm')
    expect(confirmBtn?.disabled).toBe(false)
    expect(confirmBtn?.textContent).toContain('移动到「TargetDir」')
    confirmBtn?.click()
    expect(selectedTargets).toEqual([{ parentId: 'f-target', parentPath: 'TargetDir' }])
    app.unmount()
  })
})
