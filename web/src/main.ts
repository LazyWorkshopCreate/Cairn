import { createApp } from 'vue'
import App from './App.vue'
import './style.css'
// 手机端规则必须晚于桌面密度加载，才能在相同选择器权重下覆盖它。
import './mobile/mobile.css'
import { router } from './router'

const app = createApp(App)
app.use(router)
void router.isReady().then(() => app.mount('#app'))
