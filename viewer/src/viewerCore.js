export function parseAllowedOrigins(configured, current = globalThis.location?.origin) {
  const origins = new Set()
  for (const value of [current, ...String(configured ?? '').split(/[\s,]+/)]) {
    if (!value) continue
    try {
      const url = new URL(value)
      if (['http:', 'https:'].includes(url.protocol) && !url.username && !url.password
          && url.pathname === '/' && !url.search && !url.hash) origins.add(url.origin)
    } catch {
      // Only exact, normalized origins participate in the handshake.
    }
  }
  return origins
}

export function isTrustedParent(event, parent, allowedOrigins) {
  return event.source === parent && allowedOrigins.has(event.origin)
}

export function computeHiDpiViewport(baseWidth, baseHeight, rawDpr = 1) {
  const numericDpr = Number(rawDpr)
  const dpr = Number.isFinite(numericDpr) && numericDpr > 0
    ? Math.max(1, Math.min(3, numericDpr))
    : 1
  return {
    dpr,
    cssWidth: Math.max(1, Math.floor(baseWidth)),
    cssHeight: Math.max(1, Math.floor(baseHeight)),
    pixelWidth: Math.max(1, Math.floor(baseWidth * dpr)),
    pixelHeight: Math.max(1, Math.floor(baseHeight * dpr)),
  }
}

export function computeFitScale(pageWidth, stageWidth, minScale = 0.25, maxScale = 3) {
  const pw = Number(pageWidth)
  const sw = Number(stageWidth)
  if (!Number.isFinite(pw) || pw <= 0 || !Number.isFinite(sw) || sw <= 0) {
    return 1.2
  }
  const fitted = Math.round((sw / pw) * 100) / 100
  return Math.max(minScale, Math.min(maxScale, fitted))
}

export function createRenderScheduler(runRender) {
  let active = false
  let dirty = false
  let inFlight = null

  async function drain() {
    active = true
    try {
      while (dirty) {
        dirty = false
        await runRender()
      }
    } finally {
      active = false
    }
  }

  return {
    schedule() {
      dirty = true
      if (!active) {
        inFlight = drain()
      }
      return inFlight
    },
  }
}
