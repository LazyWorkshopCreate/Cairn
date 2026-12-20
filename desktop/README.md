# Cairn 桌面客户端

Cairn 使用 Tauri 2 加载本地工作台。服务端独立运行。桌面端通过 Rust 请求管理接口。系统钥匙串 `cairn-desktop` 保存凭据和本地数据密钥，`desktop.json` 保存管理地址、服务器实例标识及局域网 HTTP 同意记录。

## 配对与恢复

从已配对浏览器的个人设置或服务端命令 `cairn-server pair desktop` 获取一次性配对链接。打开或粘贴 `cairn://pair` 链接，也可手动输入地址与配对码。确认之后才兑换配对码。公网地址必须使用 HTTPS。局域网 HTTP 需要单独同意。

断网时，可打开已缓存的知识库、图片和 PDF，搜索本地索引，编辑 Markdown 或 HTML。任务、报表和站点管理需要联网。离线租约到期后，重新连接可恢复访问。设备撤销后，可先导出待同步草稿，再确认断开旧授权并重新配对。

## Linux 构建

安装 WebKitGTK 4.1 开发依赖、Rust、Node.js 和 npm。分别在 `web/` 和 `viewer/` 运行 `npm ci`，再从仓库根目录执行以下命令。

```sh
npm --prefix desktop ci
npm --prefix desktop run stage
cargo build --manifest-path desktop/src-tauri/Cargo.toml --locked
npm --prefix desktop run build
```

`stage` 将工作台和包含 `cmaps/` 的 PDF 查看器放入桌面前端构建目录。打包命令会自动运行这一步。Linux 包名为 cairn-desktop，桌面入口与窗口显示 Cairn。

日常测试运行 `cargo test --manifest-path desktop/src-tauri/Cargo.toml --locked`。真实服务端验收前，构建 Release 版 `Cairn.Server`，用 `CAIRN_DESKTOP_TEST_CONNECTION_STRING` 指定一个**临时空库**的 PostgreSQL 18 连接字符串，再执行：

```sh
cargo test --manifest-path desktop/src-tauri/Cargo.toml --locked kestrel_pair_offline_conflict_expiry_and_revocation -- --ignored
```

该测试启动并重启真实服务端，通过可注入的凭据存储验证写入失败回滚、断网读写、冲突处理、租约与撤销。系统钥匙串和安装器的验证需在对应原生系统执行。
