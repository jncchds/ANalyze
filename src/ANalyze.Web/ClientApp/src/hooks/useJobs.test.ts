import { describe, expect, it } from 'vitest'
import { refreshes } from './useJobs'

describe('refreshes', () => {
  it('reads the disk again only when a job is done', () => {
    for (const key of ['disk', 'hex', 'archive']) {
      expect(refreshes(key, 'walk')).toBe(false)
      expect(refreshes(key, 'step')).toBe(false)
      expect(refreshes(key, 'done')).toBe(true)
    }
  })

  it('keeps folder sizes current during a walk, and nothing heavier', () => {
    expect(refreshes('children', 'walk')).toBe(true)
    expect(refreshes('search', 'walk')).toBe(false)
    expect(refreshes('search', 'step')).toBe(true)
  })

  it('never refetches settings for a job', () => {
    expect(refreshes('config', 'done')).toBe(false)
  })
})
