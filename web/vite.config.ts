import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

const KATEX_FONT_PATTERN = /^\/fonts\/(KaTeX_[A-Za-z0-9_-]+\.woff2)$/
const apiProxyTarget = process.env.VITE_API_PROXY_TARGET || 'http://127.0.0.1:18760'
const usePolling = process.env.CHOKIDAR_USEPOLLING === 'true'
const proxyTarget = { target: apiProxyTarget, changeOrigin: false }

export default defineConfig({
  plugins: [vue(), {
    name: 'markdown-preview-themes',
    configureServer(server) {
      server.middlewares.use((request, response, next) => {
        const pathname = request.url?.split('?')[0] ?? ''
        const theme = /^\/markdown-theme-(light|dark|system)\.css$/.exec(pathname)?.[1]
        if (theme) {
          const filename = theme === 'system' ? 'github-markdown.css' : `github-markdown-${theme}.css`
          response.setHeader('Content-Type', 'text/css; charset=utf-8')
          response.end(readFileSync(new URL(`./node_modules/github-markdown-css/${filename}`, import.meta.url)))
          return
        }
        if (pathname === '/katex.min.css') {
          response.setHeader('Content-Type', 'text/css; charset=utf-8')
          response.end(readFileSync(new URL('./node_modules/katex/dist/katex.min.css', import.meta.url)))
          return
        }
        const fontFile = KATEX_FONT_PATTERN.exec(pathname)?.[1]
        if (fontFile) {
          response.setHeader('Content-Type', 'font/woff2')
          response.end(readFileSync(new URL(`./node_modules/katex/dist/fonts/${fontFile}`, import.meta.url)))
          return
        }
        return next()
      })
    },
    generateBundle() {
      for (const theme of ['light', 'dark', 'system']) {
        const filename = theme === 'system' ? 'github-markdown.css' : `github-markdown-${theme}.css`
        this.emitFile({ type: 'asset', fileName: `markdown-theme-${theme}.css`,
          source: readFileSync(new URL(`./node_modules/github-markdown-css/${filename}`, import.meta.url)) })
      }
      this.emitFile({ type: 'asset', fileName: 'markdown-theme-license.txt',
        source: readFileSync(new URL('./node_modules/github-markdown-css/license', import.meta.url)) })
      this.emitFile({ type: 'asset', fileName: 'katex.min.css',
        source: readFileSync(new URL('./node_modules/katex/dist/katex.min.css', import.meta.url)) })
      for (const file of readdirSync(new URL('./node_modules/katex/dist/fonts', import.meta.url))) {
        if (!file.endsWith('.woff2')) continue
        this.emitFile({ type: 'asset', fileName: `fonts/${file}`,
          source: readFileSync(new URL(`./node_modules/katex/dist/fonts/${file}`, import.meta.url)) })
      }
    }
  }],
  build: {
    target: 'chrome109',
    cssTarget: 'chrome109',
    manifest: true,
    rollupOptions: {
      input: {
        main: fileURLToPath(new URL('./index.html', import.meta.url)),
        share: fileURLToPath(new URL('./src/share/main.ts', import.meta.url)),
      }
    }
  },
  server: {
    watch: usePolling ? { usePolling: true } : undefined,
    fs: {
      allow: [
        fileURLToPath(new URL('.', import.meta.url)),
        fileURLToPath(new URL('../landing/assets', import.meta.url)),
      ],
    },
    proxy: {
      '/v1': proxyTarget,
      '/share': proxyTarget,
      '/connect': proxyTarget,
      '/.well-known': proxyTarget,
      '/mcp': proxyTarget,
      '/_viewer': proxyTarget,
      '/pair-web': proxyTarget,
      '/s/': proxyTarget,
      '/p/': proxyTarget,
      '/downloads': proxyTarget,
      '/agent-setup.md': proxyTarget,
    }
  }
})
