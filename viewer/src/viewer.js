// 独立源 viewer：无 Cookie、无网络请求、无管理凭据。
// 唯一输入是宿主通过 MessageChannel 一次性握手移交的 PDF 字节。
import * as pdfjs from 'pdfjs-dist'
import workerUrl from 'pdfjs-dist/build/pdf.worker.min.mjs?url'
import {
  computeFitScale,
  computeHiDpiViewport,
  createRenderScheduler,
  parseAllowedOrigins,
  isTrustedParent,
} from './viewerCore.js'

pdfjs.GlobalWorkerOptions.workerSrc = workerUrl

const statusEl = document.getElementById('status')
const errorEl = document.getElementById('error')
const stageEl = document.getElementById('stage')
const canvas = document.getElementById('page')
const prevButton = document.getElementById('prev')
const nextButton = document.getElementById('next')
const zoomIn = document.getElementById('zoom-in')
const zoomOut = document.getElementById('zoom-out')
const fitButton = document.getElementById('fit')

const MAX_PAGES = 200
const MAX_BYTES = 64 * 1024 * 1024
const ALLOWED_PARENT_ORIGINS = parseAllowedOrigins(import.meta.env.VITE_ALLOWED_PARENT_ORIGINS)

function isBundledDesktopParent(event) {
  if (location.protocol !== 'tauri:' || location.host !== 'localhost'
    || event.source !== window.parent || window.parent !== window.top) return false
  try {
    // HTML's origin serialization for custom schemes can be opaque. Only accept
    // an accessible top-level local shell, whose origin the WebView has verified.
    return window.parent.location.protocol === 'tauri:' && window.parent.location.host === 'localhost'
  } catch {
    return false
  }
}

let port = null
let pdf = null
let pageNumber = 1
let scale = 1.2
let autoFit = window.innerWidth <= 760

function availableStageWidth() {
  const width = stageEl ? stageEl.clientWidth : window.innerWidth
  return Math.max(200, width - 20)
}

async function applyFitScale() {
  if (!pdf) return
  const page = await pdf.getPage(pageNumber)
  const baseViewport = page.getViewport({ scale: 1 })
  scale = computeFitScale(baseViewport.width, availableStageWidth())
}

function status(text) {
  statusEl.textContent = text
}

function updateControls() {
  if (!pdf) return
  prevButton.disabled = pageNumber <= 1
  nextButton.disabled = pageNumber >= pdf.numPages
}

function fail(code, detail) {
  errorEl.style.display = 'block'
  errorEl.textContent = `无法查看该文档（${code}）。${detail || ''}`
  status('查看失败')
  if (port) port.postMessage({ type: 'kb:error', code })
}

function documentOptions(data) {
  // PDF.js 参数不能替代隔离；这里是纵深防御，独立源 + 沙箱 + 桥接才是边界。
  return {
    data,
    cMapUrl: new URL('cmaps/', new URL(import.meta.env.BASE_URL, location.href)).href,
    cMapPacked: true,
    enableScripting: false,
    isEvalSupported: false,
    // 字节由宿主整份交付，不存在 range 请求。pdfjs-dist 4.10.38 的类型文档
    // 明确要求 disableAutoFetch 必须同时 disableStream 才正确工作；只开前者
    // 会让 worker 持续等待分块数据，表现为 page.render() 永不 resolve。
    disableAutoFetch: true,
    disableStream: true,
    // 只加载同源 /_viewer/pdf/cmaps/ 静态字库，connect-src 'self' 由响应头强制。
  }
}

async function performRender() {
  if (!pdf) return
  const targetPage = pageNumber
  const targetScale = scale
  try {
    const page = await pdf.getPage(targetPage)
    const viewport = page.getViewport({ scale: targetScale })
    const backing = computeHiDpiViewport(viewport.width, viewport.height, window.devicePixelRatio)
    const context = canvas.getContext('2d', { alpha: false })
    canvas.width = backing.pixelWidth
    canvas.height = backing.pixelHeight
    canvas.style.width = `${backing.cssWidth}px`
    canvas.style.height = `${backing.cssHeight}px`
    context.fillStyle = '#ffffff'
    context.fillRect(0, 0, canvas.width, canvas.height)
    const renderOptions = backing.dpr === 1
      ? { canvasContext: context, viewport }
      : { canvasContext: context, viewport, transform: [backing.dpr, 0, 0, backing.dpr, 0, 0] }
    await page.render(renderOptions).promise
    status(`第 ${targetPage} / ${pdf.numPages} 页 · ${Math.round(targetScale * 100)}%`)
    updateControls()
    if (port) port.postMessage({ type: 'kb:rendered', page: targetPage, pages: pdf.numPages })
  } catch (error) {
    fail('render_failed', String(error && error.message ? error.message : error))
  }
}

const renderScheduler = createRenderScheduler(performRender)

function render() {
  if (!pdf) return Promise.resolve()
  updateControls()
  return renderScheduler.schedule()
}

function onPortMessage(event) {
  const message = event.data
  if (!message || typeof message !== 'object') return
  if (message.type !== 'kb:document') return
  const buffer = message.data
  if (!(buffer instanceof ArrayBuffer) || buffer.byteLength === 0 || buffer.byteLength > MAX_BYTES) {
    fail('invalid_document')
    return
  }
  port.onmessage = null
  const bytes = new Uint8Array(buffer)
  if (String.fromCharCode(...bytes.slice(0, 5)) !== '%PDF-') {
    fail('not_a_pdf')
    return
  }
  status('正在解析…')
  pdfjs.getDocument(documentOptions(bytes)).promise.then(async (doc) => {
    if (doc.numPages > MAX_PAGES) {
      await doc.destroy()
      fail('too_many_pages')
      return
    }
    pdf = doc
    pageNumber = 1
    if (autoFit) {
      await applyFitScale()
    }
    await render()
  }).catch((error) => fail('parse_failed', String(error && error.message ? error.message : error)))
}

function onInit(event) {
  // 只接受来自可信应用壳、且携带 MessageChannel port 的首条握手消息。
  if (window.parent === window) return
  const trustedWeb = isTrustedParent(event, window.parent, ALLOWED_PARENT_ORIGINS)
  if (!trustedWeb && !isBundledDesktopParent(event)) return
  const data = event.data
  if (!data || data.type !== 'kb:init' || data.version !== 1 || data.source !== 'cairn-shell') return
  if (!event.ports || event.ports.length !== 1 || port !== null) return
  window.removeEventListener('message', onInit)
  port = event.ports[0]
  port.onmessage = onPortMessage
  port.start()
  status('已连接，等待文档字节…')
  port.postMessage({ type: 'kb:ready' })
}

window.addEventListener('message', onInit)

prevButton.addEventListener('click', () => {
  if (pdf && pageNumber > 1) { pageNumber -= 1; render() }
})
nextButton.addEventListener('click', () => {
  if (pdf && pageNumber < pdf.numPages) { pageNumber += 1; render() }
})
zoomIn.addEventListener('click', () => {
  autoFit = false
  scale = Math.min(3, Math.round((scale + 0.2) * 100) / 100)
  render()
})
zoomOut.addEventListener('click', () => {
  autoFit = false
  scale = Math.max(0.25, Math.round((scale - 0.2) * 100) / 100)
  render()
})
fitButton?.addEventListener('click', async () => {
  autoFit = true
  await applyFitScale()
  await render()
})
window.addEventListener('resize', () => {
  if (!pdf || !autoFit) return
  void applyFitScale().then(() => render())
})

// 除加载同源 /_viewer/pdf/cmaps/ 字库外不发起任何外部请求；CSP connect-src 'self' 兜底。
