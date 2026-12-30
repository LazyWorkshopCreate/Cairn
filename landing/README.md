# Cairn 独立落地页（`landing/`）

零构建、纯 HTML/CSS/原生 JavaScript 的中英双语产品落地页，直接复用 [Cairn 视觉规范](../docs/guides/visual-identity/README.md)与示例数据产品截图，目录完全自包含（无外部 CDN、无远程字体、无内联脚本或内联 `style` 属性），可直接托管到 GitHub Pages、Nginx 或打包发布到 Cairn `Sites`。同一目录还包含 `architecture.html` / `architecture.css` / `architecture.js` 组成的**单所有者架构与安全边界交互全景页**（四域安全拓扑、部署形态模拟器、请求安全闸门步进演练），入口见首页导航「架构与安全 / Architecture」。

## 本地预览

```bash
python3 -m http.server 8000 --directory landing
```

访问 `http://127.0.0.1:8000`，右上角（及页脚）支持一键切换中文 / English；语言偏好会尝试写入 `localStorage`（若处于不透明沙箱源下存储不可用，会自动降级为当前页面生效）。

## 打包发布到 Cairn Sites

```bash
(cd landing && zip -r ../cairn-landing.zip index.html architecture.html styles.css architecture.css main.js architecture.js assets)
```

在 Cairn 工作台的「站点」模块上传 `cairn-landing.zip` 即可发布，支持历史版本预览与一键回滚。

## 部署到 GitHub Pages / Nginx

### 自动部署（GitHub Pages）

仓库已配置 [Pages 部署工作流](../.github/workflows/pages.yml)与[静态页归集脚本](../.github/scripts/stage-pages-site.sh)：

- **仅公开非 Fork 仓库部署**：部署任务通过 `github.event.repository.private == false && github.event.repository.fork == false` 门禁控制。私有开发仓库与社区 Fork 会自动跳过部署，不会产生报错或泄露。
- **触发时机**：监听 `main` 分支上 `landing/**`、`docs/releases/**`、`.github/workflows/pages.yml` 与 `.github/scripts/stage-pages-site.sh` 的推送（发版提交新增 `docs/releases/v*.md` 时自动触发，避免 tag 推送受 `github-pages` 环境默认仅允许 `main` 分支的保护规则拦截），同时支持 `workflow_dispatch` 手动触发。
- **安全与白名单归集**：归集脚本仅拷贝 `index.html`、`styles.css`、`main.js`、`architecture.html`、`architecture.css`、`architecture.js`、`404.html`、`robots.txt`、`sitemap.xml`、`CNAME` 与 `assets/`（排除 `README.md` 与隐藏文件），并在上传前校验 `CNAME` 格式、`https://cairn.lazyworkshop.site/` 元数据、公开仓库地址、无私有仓库标识泄露、无内联脚本 / 内联 `style=` 属性以及全部 `assets/` 资源引用有效。
- **自定义域名校验提示**：使用 GitHub Actions 部署时，GitHub Pages 以仓库设置中的 `Custom domain` 为准（不依赖产物内的 `CNAME` 驱动路由）；`landing/CNAME` 仅作为单一域名真值与兼容文件。若 `actions/configure-pages` 返回的 `host` 与 `landing/CNAME` 不一致，工作流会输出警告提醒。

### 公开开源仓与 DNS 一次性配置清单

在公开开源仓库（`LazyWorkshopCreate/Cairn`）和域名服务商（`lazyworkshop.site`）侧完成以下配置：

1. **配置 DNS `CNAME` 记录**：添加主机记录 `cairn`，指向 `lazyworkshopcreate.github.io`（若使用 Cloudflare，首次签发 TLS 证书期间先设为仅 DNS / 灰云，待 HTTPS 生效后再决定是否开启代理）。
2. **推荐：验证域名所有权**：在 GitHub 组织 / 账号设置中为 `lazyworkshop.site` 完成 DNS TXT 验证，防止子域被他人接管。
3. **绑定 GitHub Pages**：进入公开仓库 `Settings -> Pages`，将 `Source` 设为 `GitHub Actions`；在 `Custom domain` 中填入 `cairn.lazyworkshop.site` 并点击 `Save`，等待 DNS 检查与 TLS 证书签发完成后勾选 `Enforce HTTPS`。
4. **可选：设置仓库简介主页**：在公开仓库 `About -> Website` 中填入 `https://cairn.lazyworkshop.site/`。
5. **触发首次部署并验收**：在公开仓库 `main` 分支推送下一版本发布提交，或手动执行 `Actions -> Deploy Landing Page -> Run workflow`，随后确认 `https://cairn.lazyworkshop.site/` 正常加载、`/README.md` 返回 `404` 且任意不存在路径展示双语 `404.html` 页面。

### Nginx / 静态托管

直接将归集后的目录（或 `landing/` 中的静态文件，排除 `README.md`）作为静态站点根目录发布即可，无需 Node.js 构建步骤；可将不存在的路径回退至 `404.html`。
