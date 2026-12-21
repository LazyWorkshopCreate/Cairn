// 所有路由都是交互稿中的视图，没有对服务端的请求。
document.addEventListener('click', e => {
  const el = e.target.closest('[data-do]')
  if (!el) return
  const command = el.dataset.do
  if (pop.contains(el) && command !== 'dismiss') pop.close()
  if (el.hasAttribute('data-result')) closeLayer()
  dispatch(command, el)
})
document.addEventListener('input', e => {
  const el = e.target
  if (el.dataset.field) editDraft(el)
  if (el.dataset.input) inputHandlers[el.dataset.input]?.(el.value, el)
})

for (const dialog of [layer, pop]) {
  dialog.addEventListener('cancel', e => {
    e.preventDefault()
    if (dialog === layer) closeLayer()
    else pop.close()
  })
  let backdrop = false
  dialog.addEventListener('pointerdown', e => { backdrop = e.target === dialog })
  dialog.addEventListener('click', e => {
    if (!backdrop || e.target !== dialog) return
    if (dialog === layer) closeLayer()
    else pop.close()
  })
}

document.addEventListener('keydown', e => {
  if (e.isComposing) return
  const key = e.key
  const command = (e.metaKey || e.ctrlKey) && !e.altKey
  if (command && ['k', 's'].includes(key.toLowerCase())) e.preventDefault()
  if (pop.open || layer.open) {
    if (key === 'Escape') {
      e.preventDefault()
      return pop.open ? pop.close() : closeLayer()
    }
    const options = pop.open ? $$('button', pop) : $$('[data-result]', layer)
    if (options.length && (key === 'ArrowDown' || key === 'ArrowUp')) {
      e.preventDefault()
      const direction = key === 'ArrowDown' ? 1 : -1
      const index = options.indexOf(e.target)
      if (index === 0 && direction < 0 && !pop.open) return $('input', layer).focus()
      options[(index + direction + options.length) % options.length].focus()
    }
    if (key === 'Enter' && e.target.matches('input')) {
      e.preventDefault()
      if (e.target.dataset.input === 'global') options[0]?.click()
      else if (ui.layer?.accept) actions.accept()
    }
    return
  }
  if (s.scene) return
  if (command && key.toLowerCase() === 'k') return actions.search()
  if (command && key.toLowerCase() === 's' && dirty()) return actions.saveDoc()
  if (key === 'Escape') {
    if (s.panel) actions.closePanel()
    else if (s.focus) actions.focus()
  }
})

function resize() {
  const prev = document.body.dataset.layout
  const narrow = document.body.dataset.narrow
  measure()
  if (pop.open) pop.close()
  if (prev !== document.body.dataset.layout || narrow !== document.body.dataset.narrow) {
    render()
    if (ui.layer?.type === 'review') drawLayer()
  }
}

const params = new URLSearchParams(location.search)
if (params.get('layout')?.toLowerCase() === 'b') s.layout = 'b'
if (params.get('client') === 'desktop') s.device = 'desktop'
if (params.get('phone') === '1' && innerWidth > 760) previewPhone(true)
measure()
const first = params.get('view')
if (first && Object.hasOwn(tour, first)) tour[first]()
else render()
if (first === 'review') actions.review()
window.addEventListener('resize', resize)
