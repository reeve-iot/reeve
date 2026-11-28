const configuredApiBaseUrl = (import.meta.env.VITE_API_BASE_URL ?? '').trim().replace(/\/$/, '')
const forceAbsoluteApiBaseUrl = String(import.meta.env.VITE_FORCE_ABSOLUTE_API_BASE_URL ?? '').toLowerCase() === 'true'

export function getApiBaseUrl() {
  if (import.meta.env.DEV && !forceAbsoluteApiBaseUrl) {
    return ''
  }

  return configuredApiBaseUrl
}

export function resolveApiUrl(path: string) {
  if (!configuredApiBaseUrl) {
    return path
  }

  return new URL(path, `${configuredApiBaseUrl}/`).toString()
}

export function resolveHubUrl(path: string) {
  if (!configuredApiBaseUrl) {
    return path
  }

  const origin = new URL(configuredApiBaseUrl).origin
  return new URL(path, `${origin}/`).toString()
}
