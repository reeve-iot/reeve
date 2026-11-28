import { describe, expect, it } from 'vitest'
import {
  canonicalDecimalText,
  decimalRangeProblem,
  decimalTextProblem,
  formatDecimalInput,
  parseDecimal,
} from './decimal'

const LOCALES = ['pl-PL', 'en-US', 'de-DE', 'de-CH', 'fr-FR', 'es-ES', 'it-IT', 'nl-NL', 'pt-BR', 'en-IN']

function sampleValues(count: number): number[] {
  let seed = 0x9e3779b9
  const next = () => {
    seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0
    return seed
  }
  const values: number[] = []
  for (let i = 0; i < count; i++) {
    const digits = String(next()) + String(next())
    const significant = digits.slice(0, 1 + (next() % 17)).replace(/^0+/, '') || '1'
    const exponent = (next() % 41) - 15
    const sign = next() % 2 === 0 ? '' : '-'
    values.push(Number(`${sign}${significant}e${exponent}`))
  }
  return values
}

const EDGE_VALUES = [
  0, 1, -1, 1.125, -1.125, 52.229, -12.375, 3.215, 21.125, 1000, 1500, 123456.789, 999.999, 0.001, 0.85, 1.1,
  0.1 + 0.2, 1e-7, 1.25e-7, 1.234567890123e-9, -3.14e-12, 5e-324, 1e21, 2.5e25, -1.5e22, 1e300,
  Number.MAX_SAFE_INTEGER, Number.MAX_VALUE,
]

describe('parseDecimal', () => {
  it.each([
    ['1.1', 1.1],
    ['1,1', 1.1],
    ['0.85', 0.85],
    ['0,85', 0.85],
    ['-2,5', -2.5],
    ['+3', 3],
    ['.5', 0.5],
    [',5', 0.5],
    ['7.', 7],
    ['  42  ', 42],
    ['0', 0],
  ])('reads %j as %d in any locale', (raw, expected) => {
    expect(parseDecimal(raw, 'pl-PL')).toBe(expected)
    expect(parseDecimal(raw, 'en-US')).toBe(expected)
  })

  it('accepts the locale decimal separator when it is neither point nor comma', () => {
    expect(parseDecimal('1٫5', 'ar-EG')).toBe(1.5)
    expect(parseDecimal('1٫5', 'en-US')).toBeNaN()
  })

  it.each(['', '   ', 'abc', '1.1.1', '1,1,1', '1.234,5', '1 000', '1e3', '-', '.', '1-', '0x10', 'Infinity', '1..2'])(
    'refuses %j instead of guessing',
    (raw) => {
      expect(parseDecimal(raw, 'pl-PL')).toBeNaN()
    },
  )
})

describe('a thousands group the locale would write', () => {
  it.each([
    ['1,500', 'en-US', '"1,500" is ambiguous: type 1500 for the whole number, or 1.5'],
    ['-12,250', 'en-US', '"-12,250" is ambiguous: type -12250 for the whole number, or -12.25'],
    ['1.500', 'de-DE', '"1.500" is ambiguous: type 1500 for the whole number, or 1,5'],
  ])('refuses %j in %s and says both readings', (raw, locale, message) => {
    expect(parseDecimal(raw, locale)).toBeNaN()
    expect(decimalTextProblem(raw, locale)).toBe(message)
  })

  it.each([
    ['1,500', 'pl-PL', 1.5],
    ['1.500', 'en-US', 1.5],
    ['1,5', 'en-US', 1.5],
    ['0,850', 'en-US', 0.85],
    ['1,2345', 'en-US', 1.2345],
    ['1500', 'en-US', 1500],
  ])('reads %j in %s, where no grouping can be meant, as %d', (raw, locale, expected) => {
    expect(parseDecimal(raw, locale)).toBe(expected)
  })
})

describe('decimalRangeProblem', () => {
  it.each([
    [5, { min: 0, max: 1 }, 'Must be between 0 and 1'],
    [-1, { min: 0 }, 'Must be at least 0'],
    [200, { max: 180 }, 'Must be at most 180'],
    [50.5, { step: 1 }, 'Enter a whole number'],
    [0.75, { min: 0, max: 1, step: 0.05 }, null],
    [42, { min: 0, max: 100, step: 1 }, null],
  ])('says %d against %j is %j', (value, range, expected) => {
    expect(decimalRangeProblem(value, range)).toBe(expected)
  })
})

describe('the grammar round trip: parseDecimal(formatDecimalInput(x, L), L) === x', () => {
  const values = [...EDGE_VALUES, ...sampleValues(500)]

  it.each(LOCALES)('holds in %s for edge values and 500 sampled doubles', (locale) => {
    const broken = values.filter((value) => parseDecimal(formatDecimalInput(value, locale), locale) !== value)
    expect(broken.map((value) => [value, formatDecimalInput(value, locale)])).toEqual([])
  })

  it.each(LOCALES)('writes the decimal mark of %s and no grouping', (locale) => {
    const mark = new Intl.NumberFormat(locale).formatToParts(1.5).find((part) => part.type === 'decimal')?.value
    expect(formatDecimalInput(1234567.125, locale)).toBe(`1234567${mark}125`)
    expect(decimalTextProblem(formatDecimalInput(1.125, locale), locale)).toBeNull()
  })

  it('shows 1.125 and 52.229 with a comma where "." groups', () => {
    expect(formatDecimalInput(1.125, 'de-DE')).toBe('1,125')
    expect(formatDecimalInput(52.229, 'es-ES')).toBe('52,229')
    expect(formatDecimalInput(-12.375, 'pt-BR')).toBe('-12,375')
    expect(formatDecimalInput(1.125, 'en-US')).toBe('1.125')
  })
})

describe('typed input', () => {
  it.each([
    ['0,85', 'de-DE', 0.85],
    ['0.85', 'de-DE', 0.85],
    ['0,85', 'en-US', 0.85],
    ['0.85', 'en-US', 0.85],
    ['1234.5', 'de-DE', 1234.5],
    ['1234,5', 'en-US', 1234.5],
    ['21,125', 'de-DE', 21.125],
    ['21.125', 'en-US', 21.125],
    ['21.125', 'de-CH', 21.125],
    ['21,125', 'fr-FR', 21.125],
  ])('reads %j in %s as %d', (raw, locale, expected) => {
    expect(parseDecimal(raw, locale)).toBe(expected)
  })

  it.each([
    ['1,500', 'en-US', '"1,500" is ambiguous: type 1500 for the whole number, or 1.5'],
    ['1,500', 'en-IN', '"1,500" is ambiguous: type 1500 for the whole number, or 1.5'],
    ['21.125', 'de-DE', '"21.125" is ambiguous: type 21125 for the whole number, or 21,125'],
  ])('refuses a typed %j in %s with both readings', (raw, locale, message) => {
    expect(decimalTextProblem(raw, locale)).toBe(message)
    expect(parseDecimal(raw, locale)).toBeNaN()
  })
})

describe('canonical text', () => {
  it('is read back unchanged by the wire parser, whatever the browser locale', () => {
    for (const value of [...EDGE_VALUES, ...sampleValues(200)]) {
      expect(Number(canonicalDecimalText(value))).toBe(value)
    }
  })

  it('expands exponent notation digit for digit', () => {
    expect(canonicalDecimalText(1.25e-7)).toBe('0.000000125')
    expect(canonicalDecimalText(-1.5e22)).toBe('-15000000000000000000000')
  })

  it('writes nothing for no value', () => {
    expect(formatDecimalInput(null)).toBe('')
    expect(formatDecimalInput(undefined)).toBe('')
    expect(formatDecimalInput(Number.NaN)).toBe('')
    expect(canonicalDecimalText(Number.NaN)).toBe('')
  })
})
