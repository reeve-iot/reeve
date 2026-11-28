import { describe, expect, it, vi } from 'vitest'
import { cssPercentLength, formatMoney, formatNumber, formatNumberValue, formatRatioPercent, roundRatioPercent, unitFractionDigits } from './formatNumber'

describe('formatNumber', () => {
  it('prints a cubic metre as m³', () => {
    expect(formatNumber(12.5, 'm3')).toBe('12.5\u00a0m³')
  })

  it('shows whole degrees and whole percent however long the float is', () => {
    expect(formatNumber(274.96062992125985, 'degree')).toBe('275°')
    expect(formatNumber(-12.503937007874015, 'degree')).toBe('-13°')
    expect(formatNumber(53.14960629921261, 'percent')).toBe('53\u00a0%')
    expect(formatNumber(44.300000000000004, 'percent_relative_humidity')).toBe('44\u00a0%')
  })

  it('shows one decimal for a temperature and drops a trailing zero', () => {
    expect(formatNumber(22.607999999999997, 'celsius')).toBe('22.6\u00a0°C')
    expect(formatNumber(23.123456789012344, 'celsius')).toBe('23.1\u00a0°C')
    expect(formatNumber(21.04, 'celsius')).toBe('21\u00a0°C')
  })

  it('shows whole watts and lux with grouping above a thousand, and one decimal for mains volts', () => {
    expect(formatNumber(1243.6000000000001, 'watt')).toBe('1,244\u00a0W')
    expect(formatNumber(231.44, 'volt')).toBe('231.4\u00a0V')
    expect(formatNumber(52859.1, 'lux')).toBe('52,859\u00a0lx')
  })

  it('keeps precision for small readings of units that span magnitudes', () => {
    expect(formatNumber(2.6, 'volt')).toBe('2.6\u00a0V')
    expect(formatNumber(3.1, 'volt')).not.toBe(formatNumber(2.6, 'volt'))
    expect(formatNumber(2.965, 'volt')).toBe('2.97\u00a0V')
    expect(formatNumber(0.43, 'watt')).toBe('0.4\u00a0W')
    expect(formatNumber(12.4, 'watt')).toBe('12\u00a0W')
    expect(formatNumber(0.35, 'lux')).toBe('0.4\u00a0lx')
    expect(formatNumber(0.0437, 'ampere')).toBe('0.044\u00a0A')
    expect(formatNumber(5.371, 'ampere')).toBe('5.37\u00a0A')
  })

  it('shows two decimals for kilowatt-hours and amperes', () => {
    expect(formatNumber(1398.7249, 'kilowatt_hour')).toBe('1,398.72\u00a0kWh')
    expect(formatNumber(5.371, 'ampere')).toBe('5.37\u00a0A')
  })

  it('reads watt-hours from 1000 Wh up in kWh, symmetrically for negatives', () => {
    expect(formatNumber(284500, 'watt_hour')).toBe('284.5\u00a0kWh')
    expect(formatNumber(-2000, 'watt_hour')).toBe('-2\u00a0kWh')
    expect(formatNumber(839.6, 'watt_hour')).toBe('840\u00a0Wh')
  })

  it('switches to kWh when rounding carries a watt-hour reading to 1000', () => {
    expect(formatNumber(999.6, 'watt_hour')).toBe('1\u00a0kWh')
    expect(formatNumber(999.4, 'watt_hour')).toBe('999\u00a0Wh')
  })

  it('rounds halves away from zero for both signs', () => {
    expect(formatNumber(2.25, 'celsius')).toBe('2.3\u00a0°C')
    expect(formatNumber(-2.25, 'celsius')).toBe('-2.3\u00a0°C')
    expect(formatNumber(-0.5, 'percent')).toBe('-1\u00a0%')
    expect(formatNumber(1.005, 'kilowatt_hour')).toBe('1.01\u00a0kWh')
  })

  it('never prints a negative zero', () => {
    expect(formatNumber(-0.4, 'percent')).toBe(formatNumber(0, 'percent'))
    expect(formatNumber(-0.04, 'celsius')).not.toContain('-')
  })

  it('falls back to two decimals for a unit or token it does not know, and keeps the token', () => {
    expect(formatNumber(5.12345, 'furlong')).toBe('5.12\u00a0furlong')
    expect(formatNumber(3.14159)).toBe('3.14')
  })

  it('prints the number alone for a unitless reading and nothing for a non-finite one', () => {
    expect(formatNumber(42.4, 'index')).toBe('42.4')
    expect(formatNumber(142, 'lqi')).toBe('142')
    expect(formatNumber(Number.NaN, 'celsius')).toBe('')
    expect(formatNumber(Number.POSITIVE_INFINITY, 'watt')).toBe('')
  })

  it('separates the symbol from the number with a single space, except a bare degree sign', () => {
    expect(formatNumber(21, 'celsius')).toBe('21\u00a0°C')
    expect(formatNumber(15, 'watt')).toBe('15\u00a0W')
    expect(formatNumber(53, '%')).toBe('53\u00a0%')
    expect(formatNumber(21.46, '°C')).toBe('21.5\u00a0°C')
    expect(formatNumber(90, '°')).toBe('90°')
  })
})

describe('formatNumberValue and unitFractionDigits', () => {
  it('rounds for a unit given as a symbol, as a control holding only the symbol does', () => {
    expect(unitFractionDigits('°C')).toBe(unitFractionDigits('celsius'))
    expect(unitFractionDigits('%')).toBe(0)
    expect(formatNumberValue(53.14960629921261, '%')).toBe('53')
    expect(formatNumberValue(21.46, '°C')).toBe('21.5')
  })

  it('leaves the symbol to the caller', () => {
    expect(formatNumberValue(53.4, 'percent')).toBe('53')
  })
})

describe('formatRatioPercent', () => {
  it('keeps one decimal for a share and drops a trailing zero', () => {
    expect(formatRatioPercent(65.2)).toBe('65.2\u00a0%')
    expect(formatRatioPercent(60.04)).toBe('60\u00a0%')
    expect(formatRatioPercent(0.3)).toBe('0.3\u00a0%')
    expect(formatRatioPercent(33.333333)).toBe('33.3\u00a0%')
  })

  it('never reads 100 for a coverage below it that rounds to 99.5 or more', () => {
    expect(formatRatioPercent(99.46)).toBe('99.5\u00a0%')
    expect(formatRatioPercent(99.94)).toBe('99.9\u00a0%')
  })

  it('signs a rounded rise, leaves a rounded zero bare, and keeps the minus of a fall', () => {
    expect(formatRatioPercent(3.04, { signed: true })).toBe('+3\u00a0%')
    expect(formatRatioPercent(0.04, { signed: true })).toBe('0\u00a0%')
    expect(formatRatioPercent(-0.04, { signed: true })).toBe('0\u00a0%')
    expect(formatRatioPercent(-2.46, { signed: true })).toBe('-2.5\u00a0%')
    expect(roundRatioPercent(-0.04)).toBe(0)
    expect(roundRatioPercent(0.06)).toBe(0.1)
  })

  it('is empty when the value is not finite', () => {
    expect(formatRatioPercent(Number.NaN)).toBe('')
  })
})

describe('formatNumber cost', () => {
  it('builds no Intl.NumberFormat per call, whatever the unit', () => {
    formatNumber(1, 'celsius')
    const constructor = vi.spyOn(Intl, 'NumberFormat')
    try {
      for (let index = 0; index < 25; index += 1) {
        formatNumber(index + 0.25, 'celsius')
        formatNumber(index, 'lux')
        formatNumber(1000 * (index + 1), 'watt_hour')
      }
      expect(constructor).not.toHaveBeenCalled()
    } finally {
      constructor.mockRestore()
    }
  })
})

describe('formatMoney', () => {
  it.each([
    [1450, null, '1,450.00'],
    [12.5, 'PLN', 'PLN\u00a012.50'],
    [1450, 'pln', 'PLN\u00a01,450.00'],
    [7, 'not a code', '7.00'],
  ])('states %s in %s as %s, grouped like the chart axis', (amount, currency, expected) => {
    expect(formatMoney(amount, currency)).toBe(expected)
  })

  it('builds no Intl.NumberFormat per call for a currency it has seen', () => {
    formatMoney(1, 'EUR')
    const constructor = vi.spyOn(Intl, 'NumberFormat')
    try {
      for (let index = 0; index < 25; index += 1) formatMoney(index, 'EUR')
      expect(constructor).not.toHaveBeenCalled()
    } finally {
      constructor.mockRestore()
    }
  })
})

describe('cssPercentLength', () => {
  it('writes a level as a CSS length the browser accepts, clamped to the track', () => {
    expect(cssPercentLength(5)).toBe('5%')
    expect(cssPercentLength(140)).toBe('100%')
    expect(cssPercentLength(-3)).toBe('0%')
    expect(cssPercentLength(Number.NaN)).toBe('0%')
    expect(cssPercentLength(33)).not.toMatch(/[\s\u00a0]/)
  })
})
