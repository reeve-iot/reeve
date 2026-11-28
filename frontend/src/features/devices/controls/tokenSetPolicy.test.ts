import { describe, it, expect } from 'vitest'
import { parseTokenSetValue, sendableTokens, staleTokens, tokenChips } from './tokenSetPolicy'

const Offered = ['Kuchnia', 'Salon']

describe('sendableTokens', () => {
  it('drops a token the device no longer advertises', () => {
    expect(sendableTokens(['Kuchnia', 'Strych'], Offered)).toEqual(['Kuchnia'])
  })

  it('refuses a request the filter would empty, because the empty set is the whole home', () => {
    expect(sendableTokens(['Strych'], Offered)).toBeNull()
  })

  it('still passes an empty request through, because that is what asking for the whole home looks like', () => {
    expect(sendableTokens([], Offered)).toEqual([])
  })

  it('constrains nothing when the device advertises no list', () => {
    expect(sendableTokens(['Strych'], null)).toEqual(['Strych'])
    expect(sendableTokens(['Strych'], undefined)).toEqual(['Strych'])
  })
})

describe('staleTokens and tokenChips', () => {
  it('names what is chosen but no longer offered, and keeps it on screen', () => {
    expect(staleTokens(['Kuchnia', 'Strych'], Offered)).toEqual(['Strych'])
    expect(tokenChips(['Kuchnia', 'Strych'], Offered)).toEqual(['Kuchnia', 'Salon', 'Strych'])
  })

  it('shows the chosen set itself when there is no advertised list to show', () => {
    expect(staleTokens(['Strych'], null)).toEqual([])
    expect(tokenChips(['Strych'], null)).toEqual(['Strych'])
  })
})

describe('parseTokenSetValue', () => {
  it('tells "nothing chosen yet" apart from the empty set', () => {
    expect(parseTokenSetValue('')).toBeNull()
    expect(parseTokenSetValue('Kuchnia')).toBeNull()
    expect(parseTokenSetValue('[]')).toEqual([])
  })
})
