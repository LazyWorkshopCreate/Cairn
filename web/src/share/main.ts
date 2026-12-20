import { createApp } from 'vue'
import ShareViewerApp from './ShareViewerApp.vue'

const host = document.getElementById('knowledge-share-viewer-host')
if (host) {
  createApp(ShareViewerApp).mount(host)
}
