import { describe, expect, it } from 'vitest'
import { getHealthTone } from './statusTone'

describe('getHealthTone', () => {
  it("maps 'faulted' to danger so a faulted instance renders red, not info-blue", () => {
    expect(getHealthTone('Faulted')).toBe('danger')
  })

  it('is case- and whitespace-insensitive for faulted', () => {
    expect(getHealthTone('  FAULTED ')).toBe('danger')
  })

  it('keeps unhealthy/failed/error as danger and healthy as success', () => {
    expect(getHealthTone('unhealthy')).toBe('danger')
    expect(getHealthTone('error')).toBe('danger')
    expect(getHealthTone('Healthy')).toBe('success')
  })

  it('renders a configured integration nothing has checked as neutral, neither success nor an error', () => {
    expect(getHealthTone('ConfiguredNotChecked')).toBe('neutral')
  })
})
