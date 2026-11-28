const ENUM_LABELS: Record<string, string> = {
  system_off: 'Off',
  fan_only: 'Fan only',
  weekdays_weekend: 'Weekdays & weekend',
  six_one: '6 + 1 day',
  every_day: 'Every day',
  per_day: 'Per day',
  color_temp: 'Color temperature',
  prefer_primary: 'Prefer primary',
  sticky: 'Sticky',
}

const ACRONYMS: Record<string, string> = {
  hvac: 'HVAC',
  rgb: 'RGB',
  rgbw: 'RGBW',
  co2: 'CO2',
  voc: 'VOC',
  uv: 'UV',
  led: 'LED',
  ptz: 'PTZ',
  tv: 'TV',
  pm10: 'PM10',
  pm25: 'PM2.5',
}

const LOWERCASE_IDENTIFIER = /^[a-z0-9]+(?:[_/][a-z0-9]+)*$/

function splitWords(value: string): string[] {
  return value
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .split(/[\s_]+/)
    .filter((word) => word.length > 0)
}

function labelWord(word: string): string {
  return ACRONYMS[word.toLowerCase()] ?? word.toLowerCase()
}

export function formatEnumLabel(value: string | null | undefined): string {
  if (value == null) return ''
  const words = splitWords(value)
  if (words.length === 0) return ''
  const known = ENUM_LABELS[words.join('_').toLowerCase()]
  if (known !== undefined) return known
  return words
    .join(' ')
    .split('/')
    .map((part) => sentenceCase(part.trim().split(' ').filter((word) => word.length > 0)))
    .filter((part) => part.length > 0)
    .join(' / ')
}

function sentenceCase(words: string[]): string {
  const sentence = words.map(labelWord).join(' ')
  return sentence.charAt(0).toUpperCase() + sentence.slice(1)
}

export function formatOpenEnumLabel(value: string | null | undefined): string {
  if (value == null) return ''
  return LOWERCASE_IDENTIFIER.test(value) ? formatEnumLabel(value) : value
}
