<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import cairnLogo from '../../../landing/assets/cairn.svg'
import cairnInverseLogo from '../../../landing/assets/cairn-inverse.svg'
import faviconUrl from '../../../landing/assets/favicon.svg'
import screenWebTree from '../../../landing/assets/screens/web-tree.png'
import screenWebSummary from '../../../landing/assets/screens/web-summary.png'
import screenWebSplit from '../../../landing/assets/screens/web-split.png'
import screenTasks from '../../../landing/assets/screens/tasks.png'
import screenSites from '../../../landing/assets/screens/sites.png'
import screenLinuxOffline from '../../../landing/assets/screens/linux-offline.png'
import screenShare from '../../../landing/assets/screens/share.png'
import screenPhoneDocument from '../../../landing/assets/screens/phone-document.png'
import {
  externalProviderButtonLabel,
  filterValidProviders,
  validatedProviderLoginUrl,
} from '../ExternalAuthIcons'
import type { BrowserAuthProvider } from '../api'
import {
  DEPLOY_AGENT_PROMPT,
  DEPLOY_SNIPPET,
  LANDING_COPY,
  PUBLIC_RELEASES_URL,
  PUBLIC_REPO_URL,
  buildAgentSnippets,
  type AgentTabId,
  type HeroMode,
  type LandingLang,
  type WorkbenchTabId,
} from './landingCopy'
import './landing.css'

const STORAGE_KEY = 'cairn.landing.lang.v1'
const WORKBENCH_TABS: WorkbenchTabId[] = ['tree', 'summary', 'tasks', 'sites', 'offline']
const AGENT_TABS: AgentTabId[] = ['cli', 'skill', 'mcp']

const props = defineProps<{
  signedIn: boolean
  oidcEnabled: boolean
  oidcLoginUrl: string | null
  providers?: BrowserAuthProvider[]
  canBootstrap: boolean
  canonicalOrigin?: string
  demoStudioEnabled?: boolean
}>()

const emit = defineEmits<{
  'enter-workbench': []
  'open-login': []
  'open-demo-studio': []
  bootstrap: []
}>()

function readSavedLang(): LandingLang {
  try {
    const value = window.localStorage.getItem(STORAGE_KEY)
    if (value === 'zh' || value === 'en') return value
  } catch {
    // Sandboxed or privacy-restricted contexts may deny storage access.
  }
  return 'zh'
}

function saveLang(next: LandingLang) {
  try {
    window.localStorage.setItem(STORAGE_KEY, next)
  } catch {
    // Ignore storage quota or denial errors; language still updates for this session.
  }
}

const lang = ref<LandingLang>(readSavedLang())
const heroMode = ref<HeroMode>('tree')
const activeWorkbenchTab = ref<WorkbenchTabId>('tree')
const activeAgentTab = ref<AgentTabId>('cli')
const mobileMenuOpen = ref(false)
const agentCopyStatus = ref('')
const deployCopyStatus = ref('')
const deployAgentCopyStatus = ref('')
const deployAgentPrompt = computed(() => DEPLOY_AGENT_PROMPT[lang.value])
const menuToggleRef = ref<HTMLButtonElement | null>(null)
const workbenchTablistRef = ref<HTMLElement | null>(null)
const agentTablistRef = ref<HTMLElement | null>(null)

const copy = computed(() => LANDING_COPY[lang.value])
const instanceOrigin = computed(() => {
  const configured = props.canonicalOrigin?.trim().replace(/\/+$/, '')
  return configured || window.location.origin
})
const setupUrl = computed(() => `${instanceOrigin.value}/agent-setup.md`)
const agentSnippets = computed(() => buildAgentSnippets(lang.value, instanceOrigin.value))
const heroImage = computed(() => (heroMode.value === 'summary' ? screenWebSummary : screenWebTree))
const heroImageAlt = computed(() =>
  heroMode.value === 'summary' ? copy.value.heroScreenSummaryAlt : copy.value.heroScreenTreeAlt,
)
const validProviders = computed<BrowserAuthProvider[]>(() => {
  const origin = props.canonicalOrigin?.trim() ?? ''
  if (props.providers !== undefined) {
    return filterValidProviders(props.providers, origin)
  }
  if (props.oidcEnabled && props.oidcLoginUrl) {
    const safeUrl = validatedProviderLoginUrl(props.oidcLoginUrl, origin)
    if (safeUrl) {
      return [{ slug: 'legacy-env', kind: 'oidc', displayName: 'OIDC', loginUrl: safeUrl }]
    }
  }
  return []
})
const hasRawSingleInvalidProvider = computed(() => {
  if (props.signedIn) return false
  if (props.providers !== undefined) {
    return props.providers.length === 1 && validProviders.value.length === 0
  }
  return false
})
const singleProviderCta = computed(() =>
  !props.signedIn && validProviders.value.length === 1 ? validProviders.value[0]! : null,
)
const multiProviderCta = computed(() =>
  !props.signedIn && (validProviders.value.length >= 2 || hasRawSingleInvalidProvider.value),
)
const singleProviderLabel = computed(() => {
  const item = singleProviderCta.value
  if (!item) return ''
  return item.kind === 'oidc' && (!item.displayName || item.displayName === 'OIDC')
    ? copy.value.ctaOidcLogin
    : externalProviderButtonLabel(item)
})

let previousDocumentLang = ''
let previousDocumentTitle = ''

function applyDocumentMeta() {
  document.documentElement.lang = lang.value === 'en' ? 'en' : 'zh-CN'
  document.title = copy.value.title
}

function setLang(next: LandingLang) {
  lang.value = next
  saveLang(next)
  agentCopyStatus.value = ''
  deployCopyStatus.value = ''
  deployAgentCopyStatus.value = ''
}

function onPrimaryHeaderAction() {
  mobileMenuOpen.value = false
  if (props.signedIn) emit('enter-workbench')
  else emit('open-login')
}

function closeMobileMenu(restoreFocus = false) {
  mobileMenuOpen.value = false
  if (restoreFocus) void nextTick(() => menuToggleRef.value?.focus())
}

function onGlobalKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape' && mobileMenuOpen.value) {
    closeMobileMenu(true)
  }
}

async function onTabKeydown<T extends string>(
  event: KeyboardEvent,
  items: T[],
  current: T,
  container: HTMLElement | null,
  select: (next: T) => void,
) {
  const index = items.indexOf(current)
  if (index < 0) return
  let nextIndex = -1
  if (event.key === 'ArrowRight') nextIndex = (index + 1) % items.length
  else if (event.key === 'ArrowLeft') nextIndex = (index - 1 + items.length) % items.length
  else if (event.key === 'Home') nextIndex = 0
  else if (event.key === 'End') nextIndex = items.length - 1
  else return
  event.preventDefault()
  select(items[nextIndex]!)
  await nextTick()
  container?.querySelectorAll<HTMLButtonElement>('[role="tab"]')[nextIndex]?.focus()
}

async function writeClipboard(text: string) {
  if (navigator.clipboard && window.isSecureContext) {
    await navigator.clipboard.writeText(text)
    return
  }
  const helper = document.createElement('textarea')
  helper.value = text
  helper.setAttribute('readonly', '')
  helper.className = 'copy-helper'
  document.body.appendChild(helper)
  helper.select()
  const ok = document.execCommand('copy')
  helper.remove()
  if (!ok) throw new Error('copy failed')
}

async function copyAgentSnippet() {
  try {
    await writeClipboard(agentSnippets.value[activeAgentTab.value])
    agentCopyStatus.value = copy.value.commonCopied
  } catch {
    agentCopyStatus.value = copy.value.commonCopyFailed
  }
}

async function copyDeploySnippet() {
  try {
    await writeClipboard(DEPLOY_SNIPPET)
    deployCopyStatus.value = copy.value.commonCopied
  } catch {
    deployCopyStatus.value = copy.value.commonCopyFailed
  }
}

async function copyDeployAgentPrompt() {
  try {
    await writeClipboard(deployAgentPrompt.value)
    deployAgentCopyStatus.value = copy.value.commonCopied
  } catch {
    deployAgentCopyStatus.value = copy.value.commonCopyFailed
  }
}

watch(lang, applyDocumentMeta)

onMounted(() => {
  previousDocumentLang = document.documentElement.lang
  previousDocumentTitle = document.title
  applyDocumentMeta()
  document.addEventListener('keydown', onGlobalKeydown)
})

onBeforeUnmount(() => {
  document.removeEventListener('keydown', onGlobalKeydown)
  document.documentElement.lang = previousDocumentLang
  document.title = previousDocumentTitle
})
</script>

<template>
  <div class="cairn-landing">
    <a class="skip-link" href="#landing-main">{{ copy.skip }}</a>

    <header class="site-header">
      <div class="container header-inner">
        <a class="brand-link" href="#top" :aria-label="copy.brandHome">
          <img :src="cairnLogo" alt="" width="96" height="28">
        </a>

        <nav class="desktop-nav" :aria-label="copy.navLabel">
          <a href="#workbench">{{ copy.navWorkbench }}</a>
          <a href="#capabilities">{{ copy.navCapabilities }}</a>
          <a href="#security">{{ copy.navSecurity }}</a>
          <a href="#agent">{{ copy.navAgent }}</a>
          <a href="#deploy">{{ copy.navDeploy }}</a>
        </nav>

        <div class="header-actions">
          <div class="lang-switch" role="group" :aria-label="copy.langLabel">
            <button type="button" class="lang-btn" data-lang="zh" :aria-pressed="lang === 'zh'" @click="setLang('zh')">中</button>
            <button type="button" class="lang-btn" data-lang="en" :aria-pressed="lang === 'en'" @click="setLang('en')">EN</button>
          </div>
          <a class="btn-header-ghost" :href="PUBLIC_REPO_URL" target="_blank" rel="noopener noreferrer">
            <svg class="icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path d="M9 19c-4.5 1.4-4.5-2.5-6-3m12 6v-3.5c0-1 .1-1.4-.5-2 2.8-.3 5.5-1.4 5.5-6a4.6 4.6 0 0 0-1.3-3.2 4.2 4.2 0 0 0-.1-3.2s-1.1-.3-3.5 1.3a12.3 12.3 0 0 0-6.2 0C6.5 2.8 5.4 3.1 5.4 3.1a4.2 4.2 0 0 0-.1 3.2A4.6 4.6 0 0 0 4 9.5c0 4.6 2.7 5.7 5.5 6-.6.6-.6 1.2-.5 2V21"/>
            </svg>
            <span>GitHub</span>
          </a>
          <button type="button" class="btn-header-primary" @click="onPrimaryHeaderAction">
            {{ copy.ctaEnterWorkbench }}
          </button>
          <button
            ref="menuToggleRef"
            type="button"
            class="menu-toggle"
            :aria-expanded="mobileMenuOpen"
            aria-controls="landing-mobile-nav"
            :aria-label="mobileMenuOpen ? copy.closeMenu : copy.openMenu"
            @click="mobileMenuOpen = !mobileMenuOpen"
          >
            <svg class="icon icon-menu" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true">
              <path d="M4 7h16M4 12h16M4 17h16"/>
            </svg>
            <svg class="icon icon-close" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true">
              <path d="M6 6l12 12M18 6 6 18"/>
            </svg>
          </button>
        </div>
      </div>

      <div id="landing-mobile-nav" class="mobile-drawer" :hidden="!mobileMenuOpen">
        <nav :aria-label="copy.navMobileLabel">
          <a href="#workbench" @click="closeMobileMenu()">{{ copy.navWorkbench }}</a>
          <a href="#capabilities" @click="closeMobileMenu()">{{ copy.navCapabilities }}</a>
          <a href="#security" @click="closeMobileMenu()">{{ copy.navSecurity }}</a>
          <a href="#agent" @click="closeMobileMenu()">{{ copy.navAgent }}</a>
          <a href="#deploy" @click="closeMobileMenu()">{{ copy.navDeploy }}</a>
          <a :href="PUBLIC_REPO_URL" target="_blank" rel="noopener noreferrer" @click="closeMobileMenu()">GitHub ↗</a>
          <button type="button" class="mobile-drawer-action" @click="onPrimaryHeaderAction">
            {{ copy.ctaEnterWorkbench }}
          </button>
        </nav>
      </div>
    </header>

    <main id="landing-main">
      <section id="top" class="hero">
        <div class="hero-contours" aria-hidden="true"></div>
        <div class="container hero-grid">
          <div class="hero-copy">
            <p class="eyebrow">
              <span class="eyebrow-bar" aria-hidden="true"></span>
              <span>{{ copy.heroEyebrow }}</span>
            </p>
            <h1>{{ copy.heroTitle }}</h1>
            <p class="hero-lead">{{ copy.heroLead }}</p>
            <div class="hero-ctas">
              <template v-if="signedIn">
                <button type="button" class="btn btn-primary" @click="emit('enter-workbench')">
                  {{ copy.ctaEnterWorkbench }}
                </button>
                <a class="btn btn-secondary" href="#workbench">{{ copy.ctaExploreWorkbench }}</a>
              </template>
              <template v-else-if="singleProviderCta">
                <a class="btn btn-primary oidc-login" :href="singleProviderCta.loginUrl">{{ singleProviderLabel }}</a>
                <button type="button" class="btn btn-secondary" @click="emit('open-login')">
                  {{ copy.ctaPairBrowser }}
                </button>
                <button v-if="canBootstrap" type="button" class="btn btn-text" @click="emit('bootstrap')">
                  {{ copy.ctaLocalRecovery }}
                </button>
              </template>
              <template v-else-if="multiProviderCta">
                <button type="button" class="btn btn-primary" @click="emit('open-login')">
                  {{ copy.ctaSignInWorkbench }}
                </button>
                <button v-if="canBootstrap" type="button" class="btn btn-secondary" @click="emit('bootstrap')">
                  {{ copy.ctaLocalRecovery }}
                </button>
                <a class="btn btn-text" href="#workbench">{{ copy.ctaExploreWorkbench }}</a>
              </template>
              <template v-else>
                <button type="button" class="btn btn-primary" @click="emit('open-login')">
                  {{ copy.ctaPairBrowser }}
                </button>
                <button v-if="canBootstrap" type="button" class="btn btn-secondary" @click="emit('bootstrap')">
                  {{ copy.ctaLocalWorkbench }}
                </button>
                <a :class="canBootstrap ? 'btn btn-text' : 'btn btn-secondary'" href="#workbench">
                  {{ copy.ctaExploreWorkbench }}
                </a>
              </template>
              <a v-if="demoStudioEnabled" class="btn btn-text demo-studio-cta" href="/demo/studio"
                @click.prevent="emit('open-demo-studio')">
                {{ copy.ctaDemoStudio }}
              </a>
            </div>
            <ul class="hero-meta" :aria-label="copy.heroMetaLabel">
              <li>{{ copy.heroMeta1 }}</li>
              <li>{{ copy.heroMeta2 }}</li>
              <li>{{ copy.heroMeta3 }}</li>
            </ul>
          </div>

          <div class="hero-stage">
            <div class="stage-bar">
              <span class="stage-label">{{ copy.heroModeLabel }}</span>
              <div class="mode-switch" role="group" :aria-label="copy.heroModeAria">
                <button
                  type="button"
                  class="mode-btn"
                  :class="{ 'is-active': heroMode === 'tree' }"
                  data-hero-mode="tree"
                  :aria-pressed="heroMode === 'tree'"
                  @click="heroMode = 'tree'"
                >
                  {{ copy.heroModeTree }}
                </button>
                <button
                  type="button"
                  class="mode-btn"
                  :class="{ 'is-active': heroMode === 'summary' }"
                  data-hero-mode="summary"
                  :aria-pressed="heroMode === 'summary'"
                  @click="heroMode = 'summary'"
                >
                  {{ copy.heroModeSummary }}
                </button>
              </div>
            </div>

            <figure class="browser-frame">
              <div class="browser-chrome" aria-hidden="true">
                <span class="chrome-dots"><i></i><i></i><i></i></span>
                <span class="chrome-tab">
                  <img :src="faviconUrl" alt="" width="14" height="14">
                  <span>{{ copy.heroTabTitle }}</span>
                </span>
              </div>
              <img class="hero-screen" :src="heroImage" :alt="heroImageAlt" width="1440" height="900">
            </figure>

            <figure class="phone-inset" aria-hidden="true">
              <img :src="screenPhoneDocument" alt="" width="390" height="844" loading="lazy">
            </figure>
          </div>
        </div>
      </section>

      <section id="workbench" class="section section-surface">
        <div class="container">
          <div class="section-head">
            <p class="section-index">01</p>
            <div>
              <h2>{{ copy.workbenchTitle }}</h2>
              <p class="section-lead">{{ copy.workbenchLead }}</p>
            </div>
          </div>

          <div
            ref="workbenchTablistRef"
            class="showcase-tabs"
            role="tablist"
            :aria-label="copy.workbenchTablistAria"
          >
            <button
              v-for="tabId in WORKBENCH_TABS"
              :id="`landing-tab-${tabId}`"
              :key="tabId"
              type="button"
              role="tab"
              :aria-controls="`landing-panel-${tabId}`"
              :aria-selected="activeWorkbenchTab === tabId"
              :tabindex="activeWorkbenchTab === tabId ? 0 : -1"
              @click="activeWorkbenchTab = tabId"
              @keydown="onTabKeydown($event, WORKBENCH_TABS, tabId, workbenchTablistRef, next => { activeWorkbenchTab = next })"
            >
              {{ copy.workbenchTabs[tabId] }}
            </button>
          </div>

          <div class="showcase-panels">
            <div id="landing-panel-tree" class="showcase-panel" role="tabpanel" aria-labelledby="landing-tab-tree" :hidden="activeWorkbenchTab !== 'tree'">
              <div class="showcase-visual">
                <img :src="screenWebTree" :alt="copy.workbenchTreeAlt" width="1440" height="900" loading="lazy">
              </div>
              <div class="showcase-info">
                <h3>{{ copy.workbenchTreeTitle }}</h3>
                <p>{{ copy.workbenchTreeDesc }}</p>
                <ul class="check-list">
                  <li v-for="point in copy.workbenchTreePoints" :key="point">{{ point }}</li>
                </ul>
              </div>
            </div>

            <div id="landing-panel-summary" class="showcase-panel" role="tabpanel" aria-labelledby="landing-tab-summary" :hidden="activeWorkbenchTab !== 'summary'">
              <div class="showcase-visual">
                <img :src="screenWebSummary" :alt="copy.workbenchSummaryAlt" width="1440" height="900" loading="lazy">
              </div>
              <div class="showcase-info">
                <h3>{{ copy.workbenchSummaryTitle }}</h3>
                <p>{{ copy.workbenchSummaryDesc }}</p>
                <ul class="check-list">
                  <li v-for="point in copy.workbenchSummaryPoints" :key="point">{{ point }}</li>
                </ul>
              </div>
            </div>

            <div id="landing-panel-tasks" class="showcase-panel" role="tabpanel" aria-labelledby="landing-tab-tasks" :hidden="activeWorkbenchTab !== 'tasks'">
              <div class="showcase-visual showcase-duo">
                <img :src="screenTasks" :alt="copy.workbenchTasksAlt" width="1440" height="900" loading="lazy">
                <img :src="screenWebSplit" :alt="copy.workbenchSplitAlt" width="1440" height="900" loading="lazy">
              </div>
              <div class="showcase-info">
                <h3>{{ copy.workbenchTasksTitle }}</h3>
                <p>{{ copy.workbenchTasksDesc }}</p>
                <ul class="check-list">
                  <li v-for="point in copy.workbenchTasksPoints" :key="point">{{ point }}</li>
                </ul>
              </div>
            </div>

            <div id="landing-panel-sites" class="showcase-panel" role="tabpanel" aria-labelledby="landing-tab-sites" :hidden="activeWorkbenchTab !== 'sites'">
              <div class="showcase-visual">
                <img :src="screenSites" :alt="copy.workbenchSitesAlt" width="1440" height="900" loading="lazy">
              </div>
              <div class="showcase-info">
                <h3>{{ copy.workbenchSitesTitle }}</h3>
                <p>{{ copy.workbenchSitesDesc }}</p>
                <ul class="check-list">
                  <li v-for="point in copy.workbenchSitesPoints" :key="point">{{ point }}</li>
                </ul>
              </div>
            </div>

            <div id="landing-panel-offline" class="showcase-panel" role="tabpanel" aria-labelledby="landing-tab-offline" :hidden="activeWorkbenchTab !== 'offline'">
              <div class="showcase-visual showcase-duo-mixed">
                <img class="duo-wide" :src="screenLinuxOffline" :alt="copy.workbenchOfflineAlt" width="1379" height="820" loading="lazy">
                <img class="duo-narrow" :src="screenShare" :alt="copy.workbenchShareAlt" width="320" height="680" loading="lazy">
              </div>
              <div class="showcase-info">
                <h3>{{ copy.workbenchOfflineTitle }}</h3>
                <p>{{ copy.workbenchOfflineDesc }}</p>
                <ul class="check-list">
                  <li v-for="point in copy.workbenchOfflinePoints" :key="point">{{ point }}</li>
                </ul>
              </div>
            </div>
          </div>
        </div>
      </section>

      <section id="capabilities" class="section">
        <div class="container">
          <div class="section-head">
            <p class="section-index">02</p>
            <div>
              <h2>{{ copy.capTitle }}</h2>
              <p class="section-lead">{{ copy.capLead }}</p>
            </div>
          </div>

          <div class="pillars-grid">
            <article class="pillar-card">
              <div class="pillar-icon">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                  <path d="M12 6Q8 3 2.75 4.5V19Q8 17.5 12 20.5 16 17.5 21.25 19V4.5Q16 3 12 6V20.5"/>
                </svg>
              </div>
              <h3>{{ copy.capKnowledgeTitle }}</h3>
              <p>{{ copy.capKnowledgeDesc }}</p>
              <ul class="tag-row">
                <li v-for="tag in copy.capKnowledgeTags" :key="tag">{{ tag }}</li>
              </ul>
            </article>

            <article class="pillar-card">
              <div class="pillar-icon">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                  <rect x="3" y="4" width="18" height="16" rx="2.5"/>
                  <path d="M3 9h18M8.5 9v11M12.5 13h5M12.5 16h3"/>
                </svg>
              </div>
              <h3>{{ copy.capSitesTitle }}</h3>
              <p>{{ copy.capSitesDesc }}</p>
              <ul class="tag-row">
                <li v-for="tag in copy.capSitesTags" :key="tag">{{ tag }}</li>
              </ul>
            </article>

            <article class="pillar-card">
              <div class="pillar-icon">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                  <path d="m3 7 2.5 2.5L10 4M13 7h8M3 16l2.5 2.5L10 13M13 16h8"/>
                </svg>
              </div>
              <h3>{{ copy.capTasksTitle }}</h3>
              <p>{{ copy.capTasksDesc }}</p>
              <ul class="tag-row">
                <li v-for="tag in copy.capTasksTags" :key="tag">{{ tag }}</li>
              </ul>
            </article>
          </div>
        </div>
      </section>

      <section id="security" class="section section-dark">
        <div class="container">
          <div class="section-head">
            <p class="section-index">03</p>
            <div>
              <h2>{{ copy.secTitle }}</h2>
              <p class="section-lead">{{ copy.secLead }}</p>
            </div>
          </div>

          <div class="security-grid">
            <article v-for="card in copy.secCards" :key="card.title" class="security-card">
              <h3>{{ card.title }}</h3>
              <p>{{ card.desc }}</p>
            </article>
          </div>
        </div>
      </section>

      <section id="agent" class="section section-surface">
        <div class="container agent-layout">
          <div class="agent-copy">
            <p class="section-index">04</p>
            <h2>{{ copy.agentTitle }}</h2>
            <p class="section-lead">{{ copy.agentLead }}</p>
            <ul class="check-list">
              <li v-for="point in copy.agentPoints" :key="point">{{ point }}</li>
            </ul>
            <a class="agent-setup-link" :href="setupUrl">{{ copy.agentSetupLink }} ↗</a>
          </div>

          <div class="code-card">
            <div
              ref="agentTablistRef"
              class="code-tabs"
              role="tablist"
              :aria-label="copy.agentTablistAria"
            >
              <button
                v-for="tabId in AGENT_TABS"
                :id="`landing-agent-tab-${tabId}`"
                :key="tabId"
                type="button"
                role="tab"
                :aria-controls="`landing-agent-panel-${tabId}`"
                :aria-selected="activeAgentTab === tabId"
                :tabindex="activeAgentTab === tabId ? 0 : -1"
                @click="activeAgentTab = tabId"
                @keydown="onTabKeydown($event, AGENT_TABS, tabId, agentTablistRef, next => { activeAgentTab = next })"
              >
                {{ copy.agentTabs[tabId] }}
              </button>
              <button type="button" class="copy-btn" data-copy-target="agent" @click="copyAgentSnippet">
                {{ copy.commonCopy }}
              </button>
            </div>

            <div
              v-for="tabId in AGENT_TABS"
              :id="`landing-agent-panel-${tabId}`"
              :key="tabId"
              role="tabpanel"
              :aria-labelledby="`landing-agent-tab-${tabId}`"
              :hidden="activeAgentTab !== tabId"
            >
              <pre><code>{{ agentSnippets[tabId] }}</code></pre>
            </div>
            <p class="copy-status" role="status" aria-live="polite">{{ agentCopyStatus }}</p>
          </div>
        </div>
      </section>

      <section id="deploy" class="section">
        <div class="container">
          <div class="section-head">
            <p class="section-index">05</p>
            <div>
              <h2>{{ copy.deployTitle }}</h2>
              <p class="section-lead">{{ copy.deployLead }}</p>
            </div>
          </div>

          <div class="deploy-grid">
            <article v-for="card in copy.deployCards" :key="card.title" class="deploy-card">
              <h3>{{ card.title }}</h3>
              <p class="deploy-platform">{{ card.sub }}</p>
              <p>{{ card.desc }}</p>
            </article>
          </div>

          <div class="quickstart-box">
            <div class="quickstart-head">
              <h3>{{ copy.deployQuickTitle }}</h3>
              <button type="button" class="copy-btn copy-btn-light" data-copy-target="deploy" @click="copyDeploySnippet">
                {{ copy.commonCopy }}
              </button>
            </div>
            <pre><code>{{ DEPLOY_SNIPPET }}</code></pre>
            <p class="copy-status copy-status-light" role="status" aria-live="polite">{{ deployCopyStatus }}</p>
          </div>

          <div class="quickstart-box quickstart-agent">
            <div class="quickstart-head">
              <h3>{{ copy.deployAgentQuickTitle }}</h3>
              <button type="button" class="copy-btn copy-btn-light" data-copy-target="deploy-agent" @click="copyDeployAgentPrompt">
                {{ copy.commonCopy }}
              </button>
            </div>
            <p class="quickstart-lead">{{ copy.deployAgentQuickLead }}</p>
            <pre><code>{{ deployAgentPrompt }}</code></pre>
            <p class="copy-status copy-status-light" role="status" aria-live="polite">{{ deployAgentCopyStatus }}</p>
          </div>
        </div>
      </section>
    </main>

    <footer class="site-footer">
      <div class="container footer-inner">
        <div class="footer-brand">
          <img :src="cairnInverseLogo" alt="Cairn" width="102" height="30">
          <p>{{ copy.footerTagline }}</p>
          <p class="footer-stack">.NET 10 · PostgreSQL 18 · Vue 3 · Tauri 2 · Rust</p>
        </div>

        <div class="footer-links">
          <a href="#workbench">{{ copy.navWorkbench }}</a>
          <a href="#capabilities">{{ copy.navCapabilities }}</a>
          <a href="#security">{{ copy.navSecurity }}</a>
          <a href="#agent">{{ copy.navAgent }}</a>
          <a :href="PUBLIC_REPO_URL" target="_blank" rel="noopener noreferrer">GitHub ↗</a>
          <a :href="PUBLIC_RELEASES_URL" target="_blank" rel="noopener noreferrer">{{ copy.footerReleases }}</a>
        </div>

        <div class="footer-lang">
          <div class="lang-switch lang-switch-dark" role="group" :aria-label="copy.langLabel">
            <button type="button" class="lang-btn" data-lang="zh" :aria-pressed="lang === 'zh'" @click="setLang('zh')">中</button>
            <button type="button" class="lang-btn" data-lang="en" :aria-pressed="lang === 'en'" @click="setLang('en')">EN</button>
          </div>
        </div>
      </div>
    </footer>
  </div>
</template>
