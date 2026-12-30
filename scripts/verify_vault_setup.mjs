import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'

// The caller has requested an intent from the real settings page.
export async function fillSetup(binary, vault, phrase) {
  const intent = (await vault.locator('code:visible').filter({ hasText: /^cairn-server vault-setup / }).innerText()).split(' ')[2]
  assert(/^[a-f0-9-]{36}$/.test(intent))
  // Real PTY. Only the public intent ID is passed to the host. Capture output in memory.
  const result = execFileSync('script', ['-qec',
    '"$SERVER" vault-setup "$INTENT" --recovery-file "$HOME/recovery"', '/dev/null'],
  { env: { ...process.env, SERVER: binary, INTENT: intent }, stdio: ['ignore', 'pipe', 'ignore'], timeout: 15000 })
  const { code } = JSON.parse(result.toString())
  assert(/^[A-F0-9]{32}$/.test(code))
  await vault.getByLabel('一次性启用码').fill(code)
  await vault.getByLabel('设置独立库口令').fill(phrase)
  await vault.getByLabel('重复库口令').fill(phrase)
}
