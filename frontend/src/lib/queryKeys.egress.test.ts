import { describe, expect, it } from 'vitest'
import { queryKeys } from './queryKeys'

describe('queryKeys egress', () => {
  it('exposes a static allowlist tuple', () => {
    expect(queryKeys.egress.allowlist).toEqual(['admin', 'egress', 'allowlist'])
  })

  it('builds a blocked key from the filter', () => {
    const filter = { host: 'evil.test', page: 2, pageSize: 10 }
    expect(queryKeys.egressBlocked(filter)).toEqual(['admin', 'egress', 'blocked', filter])
  })
})
