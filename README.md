<div align="center">
  <img src="desktop/src-tauri/icons/icon.png" alt="Cairn icon" width="64" height="64">
  <h1>Cairn</h1>
  <p>
    <strong>Personal, single-owner, local-first knowledge base, static HTML sites &amp; task workspace.</strong><br />
    One-time key pairing · 3-level sharing &amp; dual-mode site isolation · Desktop, CLI &amp; Agent Skill
  </p>
  <p>
    <a href="https://cairn.lazyworkshop.site/">Homepage</a> ·
    <a href="#quick-start">Quick Start</a> ·
    <a href="#key-capabilities">Key Capabilities</a> ·
    <a href="docs/README.md">Architecture &amp; Docs</a> ·
    <a href="docs/releases/v0.1.0-rc.5.md">Releases</a> ·
    <a href="CONTRIBUTING.md">Contributing</a> ·
    <a href="README.zh-CN.md">简体中文</a>
  </p>
</div>

---

## Why Cairn?

**Cairn** is a self-hosted personal knowledge base, static site publishing, and task workspace built for a single owner. You can run it locally on your computer for out-of-the-box personal use, on a LAN host or NAS, or on a **public Linux server** behind HTTPS—every workbench route and management API stays strictly pairing-gated, while supporting controlled **3-level knowledge sharing** and **static HTML `Sites` hosting**.

- **Built for a Single Owner**: Every table and UI screen serves the single `LocalOwner`; external shares and public sites run behind isolated read-only, response-level sandbox boundaries, fully separated from management cookies.
- **Local-First & Publicly Pairing-Gated**: Only verified direct loopback browser connections receive passwordless bootstrap. Every non-loopback desktop app, CLI, remote browser, or public visitor requires one-time key pairing or `PersonalOidc` single-owner sign-in; unauthenticated visitors see a zero-data bilingual landing page (`/` and `/welcome`) with a dedicated `/login` entry.
- **Clean Coexistence Isolation**: Default port `18760`, bundle ID `io.cairn.desktop`, deep link scheme `cairn://`, and OS Keyring services `cairn-desktop` / `cairn-cli`, designed to coexist cleanly with other workspace tools on the same machine.

## Key Capabilities

- **Knowledge Base & 3-Level External Sharing (`/share/{slug}`)**
  - Multiple personal workspaces (`DefaultWorkspaceId`), 64-level folder trees (`TreeVersion` concurrency), CodeMirror 6, Markdown + Mermaid + KaTeX, revisions/diff/restore, and inline annotations.
  - Redesigned merged-sidebar workbench with an optional split summary browser toggle, mobile-adapted navigation, and unified search (`Ctrl/⌘ K`) powered by CJK bigram tokenization, PostgreSQL `search_documents` projection, dual-lane indexing workers, and offline SQLCipher FTS5 fallback (with built-in deterministic local safety scanning when `DEEPSEEK_API_KEY` is unset), plus resource-level Agent rules and templates.
  - Four-class HTTP response-level preview isolation (raw text `nosniff`, attachment downloads banning `.svg`/executables with `CSP: sandbox; default-src 'none'`, validated media `Range`, self-hosted PDF.js at `/_viewer/pdf/` fed over `MessageChannel`, and sandboxed HTML; `.pptx` downloads as attachments).
  - Three-level `/share/{slug}` external sharing (**whole workspace**, **subtree/subpages**, or **single page**) with optional PBKDF2 passcodes, TTL, pause/disable controls, and scriptless `<iframe srcdoc>` rendering.
- **Static HTML Sites (`Sites/`)**
  - Versioned ZIP/HTML releases with one-click rollback, historical previews, safety scanning, and optional AI summaries.
  - Three visibility modes: `Private`, `/p/{slug}` passcode short-links, and `Direct Public`, plus custom subdomains with cooldown retention, per-site `SiteCspPolicy`, and site Agent rules.
  - Adaptive dual-mode isolation: opaque-origin `CSP: sandbox` (without `allow-same-origin`) on `/s/{siteId}/` when `CAIRN_SITES_BASE_URL` is unset, or dedicated `sites.*` / `*.sites.*` hostnames returning `404` for `/v1/*`, `/mcp`, `/pair-web`, and `/connect/*` when configured.
- **Tasks & Analytics**
  - Multi-level project hierarchy (linked to knowledge workspaces and sites), standalone tasks and strict two-level `Requirement -> Subtask` breakdowns, and custom status workflows.
  - Story Points (estimates, consumption, completion settlement, and negative reversals), tags, rich descriptions and activity logs, attachment previews, and document/Git/release references.
  - List/board/Gantt views, software release ledger, custom reports, and `Asia/Shanghai` daily personal load analytics with drilldown.
- **Personal Vault & Agent-Managed Secrets**
  - Per-version AES-256-GCM envelope encryption with host-held key slots, a separate vault passphrase, per-tab unlock, value-free audit, private note links, versions/trash, encrypted backups, and isolated recovery.
  - Hand dozens or hundreds of secrets to an AI agent: grant one paired `cairn` CLI device for a limited time, and `cairn vault` can create, organize, import from `.env`, and compare values against the vault, but never reads a value, length, or digest back.
- **Single-Owner Security, One-Time Pairing & `PersonalOidc`**
  - Default-deny authentication across all data routes, raw socket peer inspection *before* `UseForwardedHeaders`, and startup-enforced `https://` + HSTS for public `CAIRN_PUBLIC_BASE_URL` and `CAIRN_SITES_BASE_URL`.
  - Short-lived SHA-256-hashed one-time pairing keys claimed atomically in a single DB transaction: `cairn://pair?s=...&k=...` for desktop clients and fragment links `/pair-web#k=...` confirmed via explicit `POST` for Host-only `HttpOnly` browser sessions.
  - Multi-provider external sign-in (Google OIDC, GitHub OAuth 2.0 Classic/App, and custom OIDC) with encrypted DB secret storage, two-stage bind/unbind, `CAIRN_DISABLE_DB_EXTERNAL_AUTH` fallback, native BFF `external_browser_login` grant (`PKCE S256`) for Desktop and `cairn auth login`, plus optional `CAIRN_AUTH_MODE=PersonalOidc` locked to `(iss, sub)` (loopback bypass disabled by default).
- **Cross-Platform Desktop, Rust CLI, Offline Skill & `/mcp`**
  - **Tauri 2 Desktop Client (`io.cairn.desktop`)**: Cold/warm `cairn://pair` deep links, flush-on-close persistence, and three-state offline handling (offline / lease expired / revoked preserving drafts) backed by SQLCipher + XChaCha20 Blob + Outbox conflict recovery.
  - **CLI & Offline Skill**: Dynamic `/agent-setup.md` via `CanonicalOriginResolver`, `cairn auth pair --server <url> --code-stdin`, OS Keyring persistence, and 4-platform offline Skill+CLI bundles (`windows-x64`, `macos-arm64`, `macos-x64`, `linux-x64`).
  - **Remote `/mcp`**: Named personal tokens (`cairn-mcp-token`) exposing 86 tools covering knowledge, tasks, and `Sites`.
- **Portable PostgreSQL 18 & Deployment**
  - Supports both embedded portable PostgreSQL 18 and external PostgreSQL 18, plus `cairn-server backup` / `restore` (write-freeze consistency window and `--revoke-all-sessions`).
  - Ships Linux `.tar.gz`/`.deb` (non-root `systemd` and private `libpq`), Windows NSIS (server + desktop + `CairnLauncher`), macOS `.pkg`/`.dmg` (`LaunchAgents`), Docker Compose, and Caddy/Nginx public TLS reverse-proxy templates.

## Quick Start

### 1. Download a Release & Verify Checksums

Download the package for your platform and `SHA256SUMS` from [GitHub Releases](https://github.com/LazyWorkshopCreate/Cairn/releases), then verify integrity before installing:

```bash
sha256sum --check SHA256SUMS --ignore-missing
```

The default server URL is `http://127.0.0.1:18760`. Visit the [product homepage](https://cairn.lazyworkshop.site/), and see the [v0.1.0-rc.5 Release Notes](docs/releases/v0.1.0-rc.5.md) and [03 · Packaging and Platforms](docs/architecture/03-packaging-and-platforms.md) for the full 15-asset inventory and upgrade notes.

> **RC Signing Notice**: `v0.1.0-rc.5` is published without commercial code-signing certificates yet—Windows `.exe` installers are unsigned, and macOS `.pkg` / `.dmg` bundles are ad-hoc signed and unnotarized. Always verify `SHA256SUMS` before running.

### 2. Deploy with Docker Compose

Deployment templates live under `deploy/`:

1. Copy [deploy/.env.example](deploy/.env.example) to `deploy/.env` and configure PostgreSQL and host settings (never commit `.env`).
2. Start the server and PostgreSQL 18 stack using [deploy/compose.yaml](deploy/compose.yaml).
3. For public internet exposure, front Cairn with HTTPS using [deploy/Caddyfile.example](deploy/Caddyfile.example) or [deploy/nginx.conf.example](deploy/nginx.conf.example), and set `CAIRN_PUBLIC_BASE_URL`, `CAIRN_KNOWN_PROXIES`, and optionally `CAIRN_SITES_BASE_URL`.
4. Generate your first one-time pairing link via the `cairn-server` local control-plane CLI (see [Packaging and Platforms](docs/architecture/03-packaging-and-platforms.md#部署入口与构建验收)).

## Repository Layout

```text
Cairn/
├── src/Cairn.Server/      # .NET 10 single-owner server (API + Workers + embedded web/dist, /_viewer/pdf/, Skill ZIPs)
├── tests/Cairn.Server.Tests/
├── web/                   # Vue 3 + TypeScript workbench UI (including standalone share entry)
├── viewer/                # Self-hosted PDF.js viewer (mounted at /_viewer/pdf/)
├── desktop/               # Tauri 2 desktop client (io.cairn.desktop, SQLCipher + Outbox offline engine)
├── cli/                   # Rust `cairn` CLI
├── skills/cairn/          # Agent Skill (SKILL.md / API.md / references)
├── deploy/                # Windows NSIS / macOS .pkg & .dmg / Linux systemd, Compose & reverse-proxy templates
├── landing/               # Zero-build bilingual static landing page (self-contained assets)
├── scripts/               # Packaging, Skill build, and documentation link-check scripts
└── docs/                  # Architecture specs, guides & release notes
```

## Documentation

- [Documentation Index](docs/README.md) (Chinese)
- [README.zh-CN.md](README.zh-CN.md) (Simplified Chinese homepage)
- [Contributing Guide](CONTRIBUTING.md) (Chinese)
- [Coding Agent Collaboration & Docs Guide](docs/guides/coding-agent-guide.md) (Chinese)
- [Public Repository Sync Policy & Provenance](docs/guides/public-repository-sync.md) (Chinese)
- [Personal Vault Usage & Recovery](docs/guides/personal-vault.md) (Chinese)
- [v0.1.0-rc.5 Release Notes](docs/releases/v0.1.0-rc.5.md) (Chinese)
- [v0.1.0-rc.4 Release Notes](docs/releases/v0.1.0-rc.4.md) (Chinese)
- [v0.1.0-rc.3 Release Notes](docs/releases/v0.1.0-rc.3.md) (Chinese)
- [v0.1.0-rc.2 Release Notes](docs/releases/v0.1.0-rc.2.md) (Chinese)
- [v0.1.0-rc.1 Release Notes](docs/releases/v0.1.0-rc.1.md) (Chinese)
- [Visual Identity & Icon Spec](docs/guides/visual-identity/README.md) · [Interactive Workbench Prototype](docs/guides/visual-identity/workbench/README.md) (Chinese)
- [01 · Product Boundaries & Isolation](docs/architecture/01-overview-and-boundaries.md) (Chinese)
- [02 · Pairing Auth & PersonalOidc](docs/architecture/02-pairing-auth-and-oidc.md) (Chinese)
- [03 · Packaging, Portable PostgreSQL & Sandbox Isolation](docs/architecture/03-packaging-and-platforms.md) (Chinese)
- [Cairn Desktop Client](desktop/README.md) · [Cairn CLI](cli/README.md) · [Cairn Agent Skill](skills/cairn/SKILL.md)

## License

Licensed under the [MIT License](LICENSE).
