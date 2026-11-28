import { describe, expect, it } from 'vitest'
import { areaDisplayName, areaDisplayNames, genericChannelToken, isUnlabelledChannel, isUnnamedArea } from './fallbackNames'

describe('areaDisplayName', () => {
  it('numbers an area by its place in the pool, not by what else is shown', () => {
    const pool = ['Area 11001', 'Kitchen', 'Area 11002']
    expect(areaDisplayName('Area 11002', pool)).toBe('Unnamed area 2')
    expect(areaDisplayName('Kitchen', pool)).toBe('Kitchen')
  })

  it('names an area outside the pool without renumbering the pool', () => {
    expect(areaDisplayName('Area 11009', ['Kitchen', 'Area 11001'])).toBe('Unnamed area 2')
    expect(areaDisplayName('Area 11001', ['Kitchen', 'Area 11001'])).toBe('Unnamed area')
    expect(areaDisplayName('Garage', ['Kitchen'])).toBe('Garage')
  })
})

describe('isUnlabelledChannel', () => {
  it.each(['', '  ', 'State', 'state', 'Channel', 'Gang', 'ch', 'State 1', 'State L2', 'state_l1', 'STATE-L3', 'stateL2'])(
    'treats the driver-shaped %j as naming no channel',
    (label) => {
      expect(isUnlabelledChannel(label)).toBe(true)
    },
  )

  it.each(['Lampki balkon', 'Stateroom', 'State of charge', 'Switch', 'Switch 3', 'Output 2', 'Channel 7', 'Gang 2 hallway', 'CH1', 'Ch1 lamp', 'Espresso'])(
    'keeps %j, a name a person may have typed',
    (label) => {
      expect(isUnlabelledChannel(label)).toBe(false)
    },
  )
})

describe('genericChannelToken', () => {
  it('reads the gang token a driver-shaped name carries and nothing from a real name', () => {
    expect(genericChannelToken('state_l2')).toBe(2)
    expect(genericChannelToken('State L1')).toBe(1)
    expect(genericChannelToken('State')).toBeNull()
    expect(genericChannelToken('state_0')).toBeNull()
    expect(genericChannelToken('Channel 3')).toBeNull()
  })
})

describe('isUnnamedArea', () => {
  it('recognises an area the device names only by its numeric id', () => {
    expect(isUnnamedArea('11001')).toBe(true)
    expect(isUnnamedArea('Area 11001')).toBe(true)
    expect(isUnnamedArea('Kitchen')).toBe(false)
    expect(isUnnamedArea('Room 2')).toBe(false)
  })
})

describe('areaDisplayNames', () => {
  it('keeps device names and names a lone unnamed area plainly', () => {
    expect(areaDisplayNames(['Kitchen', 'Area 11001'])).toEqual(['Kitchen', 'Unnamed area'])
  })

  it('numbers unnamed areas by position when there are several, so none reads alike', () => {
    expect(areaDisplayNames(['Area 11001', 'Kitchen', '11002'])).toEqual(['Unnamed area 1', 'Kitchen', 'Unnamed area 2'])
  })
})

describe('area labels', () => {
  it('shows the name an administrator gave over what the device reports', () => {
    const labels = { 'Area 11001': 'Nursery', Kitchen: 'Galley' }
    expect(areaDisplayNames(['Area 11001', 'Kitchen', 'Hall'], labels)).toEqual(['Nursery', 'Galley', 'Hall'])
    expect(areaDisplayName('Area 11001', ['Area 11001', 'Kitchen'], labels)).toBe('Nursery')
  })

  it('leaves the number of the other unnamed areas where it was when one is named', () => {
    const pool = ['Area 11001', 'Area 11002', 'Area 11003']
    expect(areaDisplayNames(pool, { 'Area 11001': 'Nursery' })).toEqual(['Nursery', 'Unnamed area 2', 'Unnamed area 3'])
  })

  it('names an area the device no longer offers by its label', () => {
    expect(areaDisplayName('Area 11009', ['Kitchen'], { 'Area 11009': 'Cellar' })).toBe('Cellar')
  })
})
