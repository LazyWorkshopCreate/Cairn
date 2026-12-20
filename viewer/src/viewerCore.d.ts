export declare function parseAllowedOrigins(raw?: string, current?: string): Set<string>
export declare function computeHiDpiViewport(
  baseWidth: number,
  baseHeight: number,
  rawDpr?: number,
): {
  dpr: number
  cssWidth: number
  cssHeight: number
  pixelWidth: number
  pixelHeight: number
}
export declare function computeFitScale(
  pageWidth: number,
  stageWidth: number,
  minScale?: number,
  maxScale?: number,
): number
export declare function createRenderScheduler(runRender: () => Promise<void>): {
  schedule(): Promise<void>
}
