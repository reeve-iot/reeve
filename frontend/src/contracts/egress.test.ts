import { describe, expect, it } from 'vitest'
import { createEgressAllowlistRequestSchema, egressAllowlistEntryResponseSchema } from './egress'
import {
  blockedEgressEntryResponseSchema,
  paginatedBlockedEgressResponseSchema,
  unblockEgressRequestSchema,
  updateEgressAllowlistEntryRequestSchema,
} from './generated/plugins'

describe('egress contracts', () => {
  it('parses an allowlist entry with a config source', () => {
    const parsed = egressAllowlistEntryResponseSchema.parse({
      id: '11111111-1111-1111-1111-111111111111',
      kind: 'Host',
      pattern: 'api.example.com',
      enabled: true,
      note: null,
      source: 'config',
      createdByUserId: null,
      createdAtUtc: '2026-01-01T00:00:00.000Z',
    })
    expect(parsed.source).toBe('config')
    expect(parsed.kind).toBe('Host')
  })

  it('rejects an unknown source', () => {
    const result = egressAllowlistEntryResponseSchema.safeParse({
      id: '11111111-1111-1111-1111-111111111111',
      kind: 'Host',
      pattern: 'x',
      enabled: true,
      note: null,
      source: 'ldap',
      createdByUserId: null,
      createdAtUtc: '2026-01-01T00:00:00.000Z',
    })
    expect(result.success).toBe(false)
  })

  it('validates a create-array request with multiple entries', () => {
    const parsed = createEgressAllowlistRequestSchema.parse({
      entries: [
        { kind: 'Host', pattern: 'a.example.com', note: null },
        { kind: 'IpAddress', pattern: '10.0.0.1' },
      ],
    })
    expect(parsed.entries).toHaveLength(2)
  })

  it('validates update, unblock and paginated blocked shapes', () => {
    expect(updateEgressAllowlistEntryRequestSchema.parse({ enabled: false }).enabled).toBe(false)
    expect(
      unblockEgressRequestSchema.parse({ blockedEgressEventId: '22222222-2222-2222-2222-222222222222' })
        .blockedEgressEventId,
    ).toBeDefined()

    const blocked = blockedEgressEntryResponseSchema.parse({
      id: '33333333-3333-3333-3333-333333333333',
      host: 'internal.local',
      port: 8080,
      scheme: 'http',
      resolvedIp: '10.0.0.5',
      reason: 'BlockedPrivateIp',
      subsystem: 'core:script',
      pluginTypeId: null,
      pluginInstanceId: null,
      workflowExecutionId: null,
      actorUserId: null,
      firstSeenUtc: '2026-07-01T00:00:00.000Z',
      lastSeenUtc: '2026-07-02T00:00:00.000Z',
      occurrenceCount: 2,
    })
    expect(blocked.reason).toBe('BlockedPrivateIp')

    const page = paginatedBlockedEgressResponseSchema.parse({ entries: [blocked], page: 1, pageSize: 25, totalCount: 1 })
    expect(page.totalCount).toBe(1)
  })
})
