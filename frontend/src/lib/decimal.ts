export const DECIMAL_INVALID_MESSAGE = 'Enter a number, e.g. 1.5 or 1,5'

const DECIMAL_TEXT = /^[+-]?(?:\d+(?:[.,]\d*)?|[.,]\d+)$/

const separatorCache = new Map<string, Intl.NumberFormatPart[]>()

function localeSeparator(locale: string | undefined, type: 'decimal' | 'group'): string | null {
  const key = locale ?? ''
  let parts = separatorCache.get(key)
  if (parts === undefined) {
    try {
      parts = new Intl.NumberFormat(locale).formatToParts(1234567.1)
    } catch {
      parts = []
    }
    separatorCache.set(key, parts)
  }
  return parts.find((part) => part.type === type)?.value ?? null
}

export function localeDecimalMark(locale?: string): string {
  return localeSeparator(locale, 'decimal') ?? '.'
}

export function decimalTextProblem(raw: string, locale?: string): string | null {
  const text = raw.trim()
  const decimal = localeDecimalMark(locale)
  const normalized = decimal !== '.' && decimal !== ',' ? text.split(decimal).join('.') : text
  if (!DECIMAL_TEXT.test(normalized)) return DECIMAL_INVALID_MESSAGE
  const group = localeSeparator(locale, 'group')
  const thousands = /^([+-]?)([1-9]\d{0,2})([.,])(\d{3})$/.exec(text)
  if (thousands && thousands[3] === group) {
    const [, sign, head, , tail] = thousands
    const asDecimal = `${sign}${head}${decimal}${tail.replace(/0+$/, '') || '0'}`
    return `"${text}" is ambiguous: type ${sign}${head}${tail} for the whole number, or ${asDecimal}`
  }
  return null
}

export function parseDecimal(raw: string, locale?: string): number {
  if (decimalTextProblem(raw, locale) !== null) return Number.NaN
  const decimal = localeDecimalMark(locale)
  const text = decimal !== '.' && decimal !== ',' ? raw.trim().split(decimal).join('.') : raw.trim()
  return Number(text.replace(',', '.'))
}

export interface DecimalRange {
  min?: number | null
  max?: number | null
  step?: number | null
}

export function decimalRangeProblem(value: number, { min, max, step }: DecimalRange): string | null {
  if (min != null && value < min) return max != null ? `Must be between ${min} and ${max}` : `Must be at least ${min}`
  if (max != null && value > max) return min != null ? `Must be between ${min} and ${max}` : `Must be at most ${max}`
  if (step != null && Number.isInteger(step) && !Number.isInteger(value)) return 'Enter a whole number'
  return null
}

export function canonicalDecimalText(value: number | null | undefined): string {
  if (value == null || !Number.isFinite(value)) return ''
  const text = String(value)
  if (!/e/i.test(text)) return text
  const [mantissa, exponent] = value.toExponential().split('e')
  const sign = mantissa.startsWith('-') ? '-' : ''
  const digits = mantissa.replace('-', '').replace('.', '')
  const point = 1 + Number(exponent)
  if (point <= 0) return `${sign}0.${'0'.repeat(-point)}${digits}`
  if (point >= digits.length) return `${sign}${digits}${'0'.repeat(point - digits.length)}`
  return `${sign}${digits.slice(0, point)}.${digits.slice(point)}`
}

export function formatDecimalInput(value: number | null | undefined, locale?: string): string {
  const canonical = canonicalDecimalText(value)
  const decimal = localeDecimalMark(locale)
  return decimal === '.' ? canonical : canonical.replace('.', decimal)
}
