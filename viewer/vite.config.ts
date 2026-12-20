import { cpSync, mkdirSync } from 'node:fs'
import { resolve } from 'node:path'
import { defineConfig } from 'vite'

function copyPdfjsCmaps() {
  return {
    name: 'copy-pdfjs-cmaps',
    closeBundle() {
      const source = resolve(import.meta.dirname, 'node_modules/pdfjs-dist/cmaps')
      const target = resolve(import.meta.dirname, 'dist/cmaps')
      mkdirSync(target, { recursive: true })
      cpSync(source, target, { recursive: true })
    },
  }
}

export default defineConfig({
  base: '/_viewer/pdf/',
  plugins: [copyPdfjsCmaps()],
  server: {
    proxy: {
      '/v1/viewer/html-preview': {
        target: process.env.VITE_API_PROXY_TARGET || 'http://127.0.0.1:18760',
        changeOrigin: false,
      },
      '/v1/viewer/html-preview-assets': {
        target: process.env.VITE_API_PROXY_TARGET || 'http://127.0.0.1:18760',
        changeOrigin: false,
      },
    },
  },
  build: {
    outDir: 'dist',
    target: 'es2022',
    assetsInlineLimit: 0,
    emptyOutDir: true,
    rollupOptions: {
      input: {
        main: resolve(import.meta.dirname, 'index.html'),
      },
    },
  },
})
