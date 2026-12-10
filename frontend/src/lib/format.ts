export function toTitleCase(value: string) {
  return value
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .replace(/[._-]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .replace(/\b\w/g, (character) => character.toUpperCase())
}

export function formatPermissionName(permissionCode: string) {
  return toTitleCase(permissionCode)
}

export function formatJson(value: unknown) {
  if (!value) {
    return 'No current state payload reported.'
  }

  if (typeof value === 'object') {
    return JSON.stringify(value, null, 2)
  }

  if (typeof value === 'string') {
    try {
      return JSON.stringify(JSON.parse(value), null, 2)
    } catch {
      return value
    }
  }

  return String(value as number | boolean | bigint)
}

export function isFreshnessStale(freshness: string) {
  return freshness.trim().toLowerCase() !== 'fresh'
}

export function normalizeText(value: string) {
  return value.trim().toLowerCase()
}
