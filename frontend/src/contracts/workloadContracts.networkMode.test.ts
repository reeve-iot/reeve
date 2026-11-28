import { describe, expect, it } from 'vitest'
import { workloadNetworkModeSchema } from './generated/workloads'

describe('WorkloadNetworkMode parsing', () => {
  it('rejects an undeclared mode rather than passing it through to the wizard', () => {
    expect(workloadNetworkModeSchema.safeParse('macvlan').success).toBe(false)
    expect(workloadNetworkModeSchema.safeParse('').success).toBe(false)
  })
})
