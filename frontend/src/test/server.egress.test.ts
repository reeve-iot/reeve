import { describe, expect, it } from 'vitest'
import { apiClient } from '../lib/api'

describe('default egress MSW handlers', () => {
  it('serves a seeded allowlist including a config and a db entry', async () => {
    const entries = await apiClient.egress.listAllowlist()
    expect(entries.some((e) => e.source === 'config')).toBe(true)
    expect(entries.some((e) => e.source === 'db')).toBe(true)
  })

  it('appends new entries on POST and reflects them on the next GET', async () => {
    const before = await apiClient.egress.listAllowlist()
    await apiClient.egress.addAllowlist({ entries: [{ kind: 'Host', pattern: 'fresh.example.com', note: null }] })
    const after = await apiClient.egress.listAllowlist()
    expect(after).toHaveLength(before.length + 1)
    expect(after.some((e) => e.pattern === 'fresh.example.com')).toBe(true)
  })

  it('serves a paginated blocked list and unblocks by id', async () => {
    const page = await apiClient.egress.getBlocked({ page: 1, pageSize: 25 })
    expect(page.totalCount).toBeGreaterThan(0)
    const target = page.entries[0]
    const created = await apiClient.egress.unblock({ blockedEgressEventId: target.id })
    expect(created.source).toBe('db')
    const after = await apiClient.egress.getBlocked({ page: 1, pageSize: 25 })
    expect(after.entries.some((e) => e.id === target.id)).toBe(false)
  })
})
