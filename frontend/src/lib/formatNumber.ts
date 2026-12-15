const UNIT_SYMBOLS: Record<string, string> = {
  kelvin: 'K',
  percent: '%',
  celsius: '°C',
  fahrenheit: '°F',
  watt_hour: 'Wh',
  kilowatt_hour: 'kWh',
  volt: 'V',
  ampere: 'A',
  watt: 'W',
  lux: 'lx',
  pascal: 'Pa',
  hectopascal: 'hPa',
  percent_relative_humidity: '%',
  second: 's',
  minute: 'min',
  microgram_per_cubic_meter: 'µg/m³',
  becquerel_per_cubic_meter: 'Bq/m³',
  currency_per_kilowatt_hour: '/kWh',
  cubic_meter_per_hour: 'm³/h',
  m3: 'm³',
  decibel: 'dB',
  parts_per_million: 'ppm',
  ppm: 'ppm',
  index: '',
  fps: 'fps',
  degree: '°',
  day: 'd',
  lqi: '',
  count: '',
}

const UNIT_DIGITS: Record<string, number> = {
  percent: 0,
  percent_relative_humidity: 0,
  degree: 0,
  kelvin: 0,
  celsius: 1,
  fahrenheit: 1,
  watt: 0,
  watt_hour: 0,
  kilowatt_hour: 2,
  volt: 1,
  ampere: 2,
  lux: 0,
  pascal: 0,
  hectopascal: 0,
  decibel: 0,
  parts_per_million: 0,
  ppm: 0,
  becquerel_per_cubic_meter: 0,
  currency_per_kilowatt_hour: 3,
  microgram_per_cubic_meter: 1,
  cubic_meter_per_hour: 1,
  index: 1,
  minute: 1,
  fps: 0,
  day: 0,
  lqi: 0,
  count: 0,
}
const DEFAULT_DIGITS = 2

const SMALL_VALUE_DIGITS: Record<string, { below: number; digits: number }> = {
  volt: { below: 10, digits: 2 },
  watt: { below: 10, digits: 1 },
  lux: { below: 10, digits: 1 },
  ampere: { below: 1, digits: 3 },
}

const SYMBOL_TOKEN = new Map<string, string>()
for (const token of Object.keys(UNIT_DIGITS)) {
  const symbol = UNIT_SYMBOLS[token]
  if (symbol && !SYMBOL_TOKEN.has(symbol)) SYMBOL_TOKEN.set(symbol, token)
}

export function formatCanonicalUnit(unit: string | null | undefined): string {
  if (unit == null || unit === '') return ''
  return UNIT_SYMBOLS[unit] ?? unit
}

export function isMappedCanonicalUnit(unit: string | null | undefined): boolean {
  if (unit == null || unit === '') return false
  return Object.hasOwn(UNIT_SYMBOLS, unit)
}

export function unitFractionDigits(unit: string | null | undefined, value?: number): number {
  if (unit == null || unit === '') return DEFAULT_DIGITS
  const token = Object.hasOwn(UNIT_DIGITS, unit) ? unit : SYMBOL_TOKEN.get(unit)
  if (token === undefined) return DEFAULT_DIGITS
  const base = UNIT_DIGITS[token]
  const small = SMALL_VALUE_DIGITS[token]
  return small !== undefined && value !== undefined && Math.abs(value) < small.below ? Math.max(base, small.digits) : base
}

let numberFormat: Intl.NumberFormat | null = null

function getNumberFormat(): Intl.NumberFormat {
  numberFormat ??= new Intl.NumberFormat(undefined, {
    useGrouping: true,
    minimumFractionDigits: 0,
    maximumFractionDigits: 3,
  })
  return numberFormat
}

function roundTo(value: number, digits: number): number {
  const factor = 10 ** digits
  const rounded = (Math.sign(value) * Math.round(Number((Math.abs(value) * factor).toPrecision(15)))) / factor
  return rounded === 0 ? 0 : rounded
}

export function formatNumberValue(value: number, unit?: string | null): string {
  if (!Number.isFinite(value)) return ''
  return getNumberFormat().format(roundTo(value, unitFractionDigits(unit, value)))
}

export function formatNumber(value: number, unit?: string | null): string {
  if (!Number.isFinite(value)) return ''

  let scaled = value
  let token = unit
  if (unit === 'watt_hour' && Math.abs(roundTo(value, unitFractionDigits(unit, value))) >= 1000) {
    scaled = value / 1000
    token = 'kilowatt_hour'
  }

  return formatNumberInUnit(scaled, token)
}

function formatNumberInUnit(value: number, unit?: string | null): string {
  if (!Number.isFinite(value)) return ''
  const numberPart = formatNumberValue(value, unit)
  const symbol = formatCanonicalUnit(unit)
  if (symbol === '') return numberPart
  return symbol === '°' ? `${numberPart}°` : `${numberPart}\u00a0${symbol}`
}

const moneyFormats = new Map<string, Intl.NumberFormat>()

function moneyFormat(currency: string | null | undefined): Intl.NumberFormat {
  const code = currency?.trim().toUpperCase() ?? ''
  const cached = moneyFormats.get(code)
  if (cached) return cached
  const plain = { useGrouping: true, minimumFractionDigits: 2, maximumFractionDigits: 2 } as const
  let format: Intl.NumberFormat
  try {
    format = code === '' ? new Intl.NumberFormat(undefined, plain) : new Intl.NumberFormat(undefined, { ...plain, style: 'currency', currency: code })
  } catch {
    format = new Intl.NumberFormat(undefined, plain)
  }
  moneyFormats.set(code, format)
  return format
}

export function formatMoney(amount: number, currency?: string | null): string {
  if (!Number.isFinite(amount)) return ''
  return moneyFormat(currency).format(amount)
}

export function roundRatioPercent(value: number): number {
  return roundTo(value, 1)
}

export function formatRatioPercent(value: number, options?: { signed?: boolean }): string {
  if (!Number.isFinite(value)) return ''
  const rounded = roundRatioPercent(value)
  const sign = options?.signed && rounded > 0 ? '+' : ''
  return `${sign}${getNumberFormat().format(rounded)}\u00a0%`
}

export function cssPercentLength(value: number): string {
  return `${Number.isFinite(value) ? Math.min(100, Math.max(0, value)) : 0}%`
}
