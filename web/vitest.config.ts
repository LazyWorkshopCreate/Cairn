import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'

export default defineConfig({
  plugins: [vue()],
  test: {
    environment: 'happy-dom',
    // Exercise both the Web raw stylesheet and the desktop CSP-safe asset URL.
    css: { include: [/\/preview\/documentEnhancer\.css/] },
    environmentOptions: {
      happyDOM: {
        settings: {
          disableCSSFileLoading: true,
          disableJavaScriptFileLoading: true,
          navigation: { disableChildFrameNavigation: true }
        }
      }
    },
    include: ['src/**/*.test.ts']
  }
})
