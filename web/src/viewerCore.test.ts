import { describe, expect, it } from 'vitest'
import {
  computeHiDpiViewport,
  createRenderScheduler,
  parseAllowedOrigins,
} from '../../viewer/src/viewerCore'

describe('viewerCore', () => {
  it('uses the actual visitor origin and only accepts normalized configured HTTP origins', () => {
    const origin = 'https://work.example.test'
    expect([...parseAllowedOrigins('', origin)]).toEqual([origin])
    expect([...parseAllowedOrigins('https://proxy.example.test/ https://invalid.example.test/path *', origin)])
      .toEqual([origin, 'https://proxy.example.test'])
  })

  it('computes HiDPI backing dimensions bounded between 1x and 3x DPR', () => {
    expect(computeHiDpiViewport(600, 800, 1)).toEqual({
      dpr: 1,
      cssWidth: 600,
      cssHeight: 800,
      pixelWidth: 600,
      pixelHeight: 800,
    })
    expect(computeHiDpiViewport(600, 800, 2)).toEqual({
      dpr: 2,
      cssWidth: 600,
      cssHeight: 800,
      pixelWidth: 1200,
      pixelHeight: 1600,
    })
    expect(computeHiDpiViewport(600, 800, 5)).toEqual({
      dpr: 3,
      cssWidth: 600,
      cssHeight: 800,
      pixelWidth: 1800,
      pixelHeight: 2400,
    })
  })

  it('queues rapid pagination/zoom renders so latest state always renders', async () => {
    let targetPage = 1
    const renderedPages: number[] = []
    let releaseFirst!: () => void
    const firstGate = new Promise<void>((resolve) => {
      releaseFirst = resolve
    })

    const scheduler = createRenderScheduler(async () => {
      const pageSnapshot = targetPage
      if (renderedPages.length === 0) {
        await firstGate
      }
      renderedPages.push(pageSnapshot)
    })

    targetPage = 2
    const p1 = scheduler.schedule()
    targetPage = 3
    scheduler.schedule()
    targetPage = 4
    const p3 = scheduler.schedule()

    releaseFirst()
    await Promise.all([p1, p3])

    expect(renderedPages).toEqual([2, 4])
  })
})
