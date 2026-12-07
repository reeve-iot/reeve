import { describe, expect, it } from 'vitest'
import { formatEnumLabel, formatOpenEnumLabel } from './enumLabel'

describe('formatEnumLabel', () => {
  it('uses the explicit label for a value the app knows', () => {
    expect(formatEnumLabel('SYSTEM_OFF')).toBe('Off')
    expect(formatEnumLabel('system_off')).toBe('Off')
    expect(formatEnumLabel('PreferPrimary')).toBe('Prefer primary')
  })

  it('turns an unknown token in any casing into sentence-cased words', () => {
    expect(formatEnumLabel('HEAT_COOL')).toBe('Heat cool')
    expect(formatEnumLabel('SomeNewMode')).toBe('Some new mode')
    expect(formatEnumLabel('eco_boost2')).toBe('Eco boost2')
  })

  it('keeps an acronym word capitalised', () => {
    expect(formatEnumLabel('HVACMode')).toBe('HVAC mode')
    expect(formatEnumLabel('ABcDEfGHIjk')).toBe('A bc d ef gh ijk')
    expect(formatEnumLabel('rgb')).toBe('RGB')
    expect(formatEnumLabel('co2')).toBe('CO2')
    expect(formatEnumLabel('pm25')).toBe('PM2.5')
  })

  it('reads each side of a slashed token as its own state', () => {
    expect(formatEnumLabel('off/on')).toBe('Off / On')
    expect(formatEnumLabel('ON/OFF')).toBe('On / Off')
    expect(formatEnumLabel('heat_only/cool')).toBe('Heat only / Cool')
  })

  it('returns an empty label for no value', () => {
    expect(formatEnumLabel(null)).toBe('')
    expect(formatEnumLabel('')).toBe('')
    expect(formatEnumLabel('__')).toBe('')
  })
})

describe('formatOpenEnumLabel', () => {
  it('leaves a name the driver supplied exactly as it is', () => {
    expect(formatOpenEnumLabel('AirPlay')).toBe('AirPlay')
    expect(formatOpenEnumLabel('Fireworks 1D')).toBe('Fireworks 1D')
    expect(formatOpenEnumLabel('HDMI 1')).toBe('HDMI 1')
    expect(formatOpenEnumLabel('iPhone')).toBe('iPhone')
  })

  it('puts a lowercase identifier into words, and an all-caps canonical token is not its business', () => {
    expect(formatOpenEnumLabel('standard')).toBe('Standard')
    expect(formatOpenEnumLabel('night_mode')).toBe('Night mode')
    expect(formatOpenEnumLabel('SYSTEM_OFF')).toBe('SYSTEM_OFF')
    expect(formatEnumLabel('SYSTEM_OFF')).toBe('Off')
  })

  it('puts a lowercase slashed token into words but leaves other slashed names as supplied', () => {
    expect(formatOpenEnumLabel('off/on')).toBe('Off / On')
    expect(formatOpenEnumLabel('rgb/white')).toBe('RGB / White')
    expect(formatOpenEnumLabel('AM/FM')).toBe('AM/FM')
  })

  it('returns an empty label for no value', () => {
    expect(formatOpenEnumLabel(null)).toBe('')
  })
})
