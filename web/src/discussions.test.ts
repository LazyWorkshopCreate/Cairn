import { describe, expect, it } from 'vitest'
import { discussionMessage, revisionFromTag } from './discussions'

describe('discussion client contract', () => {
  it('converts the file ETag into a standard UUID query value', () => {
    expect(revisionFromTag('"3b7e5c9a1d2f4e6b8a0c1d2e3f4a5b6c"'))
      .toBe('3b7e5c9a-1d2f-4e6b-8a0c-1d2e3f4a5b6c')
    expect(revisionFromTag('"3b7e5c9a-1d2f-4e6b-8a0c-1d2e3f4a5b6c"'))
      .toBe('3b7e5c9a-1d2f-4e6b-8a0c-1d2e3f4a5b6c')
    expect(revisionFromTag('')).toBe('')
    expect(revisionFromTag('invalid')).toBe('')
  })

  it('maps server error codes to actionable Chinese messages', () => {
    expect(discussionMessage(422, 'anchor_ambiguous')).toContain('多次')
    expect(discussionMessage(403, 'comment_forbidden')).toContain('角色')
    expect(discussionMessage(412, 'revision_conflict')).toContain('新版本')
    expect(discussionMessage(429, '')).toContain('频繁')
  })
})
