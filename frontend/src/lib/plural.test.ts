import { describe, expect, it } from 'vitest'
import { pluralize } from './plural'

describe('pluralize', () => {
  it('uses the singular for exactly one', () => {
    expect(pluralize(1, 'action')).toBe('1 action')
  })

  it.each([0, 2, 12])('uses the plural for %i', (count) => {
    expect(pluralize(count, 'action')).toBe(`${count} actions`)
  })

  it('takes an irregular plural when given one', () => {
    expect(pluralize(2, 'entry', 'entries')).toBe('2 entries')
    expect(pluralize(1, 'entry', 'entries')).toBe('1 entry')
  })
})
