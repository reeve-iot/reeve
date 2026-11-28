import { describe, expect, it } from 'vitest'
import {
  toTitleCase,
  formatPermissionName,
  formatJson,
  isFreshnessStale,
  normalizeText,
} from './format'

describe('toTitleCase', () => {
  it('converts camelCase to Title Case', () => {
    expect(toTitleCase('camelCaseString')).toBe('Camel Case String')
  })

  it('converts dot-separated to Title Case', () => {
    expect(toTitleCase('rooms.manage')).toBe('Rooms Manage')
  })

  it('converts underscore-separated to Title Case', () => {
    expect(toTitleCase('some_key_value')).toBe('Some Key Value')
  })

  it('handles already title-cased input', () => {
    expect(toTitleCase('Hello World')).toBe('Hello World')
  })
})

describe('formatPermissionName', () => {
  it('converts permission codes to readable names', () => {
    expect(formatPermissionName('rooms.view')).toBe('Rooms View')
    expect(formatPermissionName('devices.manage')).toBe('Devices Manage')
  })
})

describe('formatJson', () => {
  it('returns placeholder for falsy values', () => {
    expect(formatJson(null)).toBe('No current state payload reported.')
    expect(formatJson(undefined)).toBe('No current state payload reported.')
    expect(formatJson('')).toBe('No current state payload reported.')
  })

  it('pretty-prints objects', () => {
    const result = formatJson({ key: 'value' })
    expect(result).toBe('{\n  "key": "value"\n}')
  })

  it('pretty-prints valid JSON strings', () => {
    const result = formatJson('{"key":"value"}')
    expect(result).toBe('{\n  "key": "value"\n}')
  })

  it('returns invalid JSON strings as-is', () => {
    expect(formatJson('not json')).toBe('not json')
  })

  it('converts numbers to strings', () => {
    expect(formatJson(42)).toBe('42')
  })
})

describe('isFreshnessStale', () => {
  it('returns false for "Fresh"', () => {
    expect(isFreshnessStale('Fresh')).toBe(false)
  })

  it('returns false for "fresh" (case-insensitive)', () => {
    expect(isFreshnessStale('fresh')).toBe(false)
  })

  it('returns true for "Stale"', () => {
    expect(isFreshnessStale('Stale')).toBe(true)
  })

  it('returns true for "Offline"', () => {
    expect(isFreshnessStale('Offline')).toBe(true)
  })
})

describe('normalizeText', () => {
  it('lowercases and trims text', () => {
    expect(normalizeText('  Hello World  ')).toBe('hello world')
  })

  it('works with already-normalized text', () => {
    expect(normalizeText('hello')).toBe('hello')
  })
})
