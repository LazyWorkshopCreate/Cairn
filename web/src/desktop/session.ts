import { invoke } from '@tauri-apps/api/core'

export interface PairingPreview {
  id: string
  server: string
  fingerprint: string | null
  privateHttp: boolean
}

export interface DesktopSession {
  accessEpoch: number
  signedIn: boolean
  instanceId: string
  userId: string | null
  displayName: string | null
  server: string
  lastVerifiedAt: string | null
}

export interface UnsyncedWorkspaceSummary {
  workspaceId: string
  workspaceName: string
  pendingOps: number
  conflicts: number
  editorBuffers?: number
}

export interface UnsyncedSummary {
  summaryVersion: number
  pendingOps: number
  conflicts: number
  editorBuffers?: number
  hasUnsynced: boolean
  workspaces: UnsyncedWorkspaceSummary[]
}

export function pendingPairing(): Promise<PairingPreview | null> {
  return invoke('pending_pairing')
}

export function bootstrapLocalServer(): Promise<boolean> {
  return invoke('bootstrap_local_server')
}

export function preparePairing(input: { link: string } | { server: string; code: string }): Promise<PairingPreview> {
  return invoke('prepare_pairing', input)
}

export function confirmPairing(id: string, privateHttp: boolean, deviceName: string): Promise<DesktopSession> {
  return invoke('confirm_pairing', { id, privateHttp, deviceName })
}

export function cancelPairing(id: string): Promise<void> {
  return invoke('cancel_pairing', { id })
}

export async function sessionStatus(): Promise<DesktopSession> {
  return invoke('session_status')
}

export type DesktopAccessStatus = 'online' | 'unpaired' | 'network_offline' | 'lease_expired' | 'device_revoked' | 'instance_mismatch'

export function desktopAccessStatus(): Promise<DesktopAccessStatus> {
  return invoke('session_access_status')
}

export function reconnectDesktop(): Promise<DesktopAccessStatus> {
  return invoke('reconnect_desktop')
}

export async function unsyncedSummary(): Promise<UnsyncedSummary> {
  return invoke<UnsyncedSummary>('unsynced_summary')
}

export async function exportAllUnsyncedDrafts(): Promise<number> {
  return invoke<number>('export_all_unsynced_drafts')
}

export async function sessionLogout(confirmedVersion?: number): Promise<void> {
  await invoke('session_logout', { confirmedVersion: confirmedVersion ?? null })
}

export async function configureServer(server: string, confirmedVersion?: number): Promise<DesktopSession> {
  return invoke<DesktopSession>('configure_server', { server, confirmedVersion: confirmedVersion ?? null })
}

export interface DesktopAuthProvider {
  slug: string
  kind: 'google' | 'github' | 'oidc' | string
  displayName: string
  loginUrl: string
}

export interface ServerAuthProvidersInfo {
  instanceId: string
  server: string
  canonicalOrigin: string
  deviceBrowserLoginEnabled: boolean
  privateHttp: boolean
  providers: DesktopAuthProvider[]
}

export function fetchServerAuthProviders(server: string, allowPrivateHttp: boolean): Promise<ServerAuthProvidersInfo> {
  return invoke<ServerAuthProvidersInfo>('fetch_server_auth_providers', { server, allowPrivateHttp })
}

export function startExternalLogin(
  server: string,
  providerSlug: string | null,
  deviceName: string,
  allowPrivateHttp: boolean,
): Promise<DesktopSession> {
  return invoke<DesktopSession>('start_external_login', { server, providerSlug, deviceName, allowPrivateHttp })
}

export function cancelExternalLogin(): Promise<void> {
  return invoke<void>('cancel_external_login')
}
