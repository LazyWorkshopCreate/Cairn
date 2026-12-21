# Cairn 独立落地页（`landing/`）

零构建、纯 HTML/CSS/原生 JavaScript 的中英双语产品落地页，直接复用 [Cairn 视觉规范](../docs/guides/visual-identity/README.md)与示例数据产品截图，目录完全自包含（无外部 CDN、无远程字体、无内联脚本或内联 `style` 属性），可直接托管到 GitHub Pages、Nginx 或打包发布到 Cairn `Sites`。

## 本地预览

```bash
python3 -m http.server 8080 --directory landing
```

访问 `http://127.0.0.1:8080`，右上角（及页脚）支持一键切换中文 / English；语言偏好会尝试写入 `localStorage`（若处于不透明沙箱源下存储不可用，会自动降级为当前页面生效）。

## 打包发布到 Cairn Sites

```bash
(cd landing && zip -r ../cairn-landing.zip index.html styles.css main.js assets)
```

在 Cairn 工作台的「站点」模块上传 `cairn-landing.zip` 即可发布，支持历史版本预览与一键回滚。

## 部署到 GitHub Pages / Nginx

直接将 `landing/` 目录作为静态站点根目录发布即可，无需 Node.js 构建步骤。
