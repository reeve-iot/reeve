import type { Alert } from '../../contracts/alertContracts'

export type AlertLink = { href: string; external: boolean }

function hasProtocol(value: string, protocols: readonly string[]): boolean {
  try {
    return protocols.includes(new URL(value).protocol)
  } catch {
    return false
  }
}

export function docsLink(alert: Pick<Alert, 'docsUrl'>): AlertLink | null {
  return alert.docsUrl && hasProtocol(alert.docsUrl, ['https:']) ? { href: alert.docsUrl, external: true } : null
}

export function fixLink(alert: Pick<Alert, 'fixRoute'>): AlertLink | null {
  const route = alert.fixRoute
  if (!route) return null
  if (route.startsWith('/') && !route.startsWith('//')) return { href: route, external: false }
  return hasProtocol(route, ['http:', 'https:']) ? { href: route, external: true } : null
}
