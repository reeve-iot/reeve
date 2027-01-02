import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { StatusTone } from '../../ui/statusTone'
import { useSeedQuery } from '../../../lib/useSeedQuery'

export function authorizationEndpointPinsPrompt(authorizationEndpoint: string): boolean {
  const queryStart = authorizationEndpoint.indexOf('?')
  if (queryStart < 0) {
    return false
  }
  return authorizationEndpoint
    .slice(queryStart + 1)
    .split('&')
    .filter((pair) => pair !== '')
    .some((pair) => {
      const separator = pair.indexOf('=')
      const name = separator < 0 ? pair : pair.slice(0, separator)
      return name.toLowerCase() === 'prompt'
    })
}

export function toneToChipColor(tone: StatusTone): 'success' | 'warning' | 'error' | 'info' | 'default' {
  switch (tone) {
    case 'success': return 'success'
    case 'warning': return 'warning'
    case 'danger': return 'error'
    case 'info': return 'info'
    default: return 'default'
  }
}

const INTEGRATION_KIND_LABELS: Record<string, string> = {
  oidc: 'OIDC',
  mqtt: 'MQTT',
}
export function formatIntegrationKind(kind: string): string {
  return INTEGRATION_KIND_LABELS[kind.toLowerCase()] ?? kind.replace(/([a-z0-9])([A-Z])/g, '$1 $2')
}

const INTEGRATION_HEALTH_LABELS: Record<string, string> = {
  ConfiguredNotChecked: 'Configured (not checked)',
  NotConfigured: 'Not configured',
}
export function formatIntegrationHealth(healthStatus: string): string {
  return INTEGRATION_HEALTH_LABELS[healthStatus] ?? healthStatus
}

export function normalizeKind(kind: string): string {
  return kind.toLowerCase().replace(/[^a-z0-9]/g, '')
}

export function useIntegrationsQuery() {
  return useSeedQuery({ queryKey: queryKeys.integrations, queryFn: ({ signal }) => apiClient.integrations.get(signal) })
}
