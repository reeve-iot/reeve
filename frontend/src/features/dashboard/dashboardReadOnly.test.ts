import { describe, expect, it } from 'vitest'

import type { ViewMode } from '../viewMode/viewMode'
import { deriveDashboardReadOnly } from './dashboardReadOnly'

const ALL_VIEW_MODES: readonly ViewMode[] = ['basic', 'advanced']

describe('deriveDashboardReadOnly', () => {
  it('readOnly derives from the view mode alone', () => {
    expect(ALL_VIEW_MODES).toEqual(['basic', 'advanced'])

    expect(deriveDashboardReadOnly('basic')).toBe(true)
    expect(deriveDashboardReadOnly('advanced')).toBe(false)

    expect(ALL_VIEW_MODES.filter((mode) => deriveDashboardReadOnly(mode))).toEqual(['basic'])
  })

  it('is a pure function of its argument — same mode, same answer, no hidden state', () => {
    for (const mode of ALL_VIEW_MODES) {
      const first = deriveDashboardReadOnly(mode)
      expect(deriveDashboardReadOnly(mode)).toBe(first)
      expect(deriveDashboardReadOnly(mode)).toBe(first)
    }
  })
})
