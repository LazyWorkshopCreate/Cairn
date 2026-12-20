import { describe, expect, it, vi } from 'vitest'
import { api } from './api'
import { applyAgentRuleTemplate, countAgentRuleRunes, getAgentInstructions, putAgentInstructions } from './agentInstructionsApi'

vi.mock('./api', () => ({ api: vi.fn() }))

describe('Agent rules', () => {
  it('applies literal names only once and picks the current date in Beijing', () => {
    const result = applyAgentRuleTemplate(
      '{{resourceName}} / {{date}} / {{manual}} / {{manual}}',
      '$& $$ ${value}\r\n{{date}}',
      new Date('2026-11-23T16:00:01Z'),
    )
    expect(result).toEqual({
      content: '$& $$ ${value} {{date}} / 2026-11-24 / {{manual}} / {{manual}}',
      unresolved: ['{{manual}}'],
    })
  })

  it('counts Unicode code points, including permitted joiners and variation selectors', () => {
    expect(countAgentRuleRunes('👩‍💻✈️中')).toBe(6)
    expect(countAgentRuleRunes('😀'.repeat(20_000))).toBe(20_000)
  })

  it('puts only the resource rule with its own ETag and bypasses the desktop cache', () => {
    void getAgentInstructions('workspace', 'guid')
    void putAgentInstructions('project', 'guid', '', '"ai-guid-3"')
    expect(api).toHaveBeenCalledWith('/v1/workspaces/guid/agent-instructions', expect.objectContaining({ networkOnly: true }))
    expect(api).toHaveBeenCalledWith('/v1/projects/guid/agent-instructions', {
      method: 'PUT', headers: { 'Content-Type': 'application/json', 'If-Match': '"ai-guid-3"' },
      body: '{"content":""}', networkOnly: true,
    })
  })
})
