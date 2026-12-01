export type PermissionRisk = 'high' | 'medium'

export const PERMISSION_LABELS: Record<string, string> = {
  'devices.read': 'Read other plugins’ devices',
  'devices.control': 'Control other plugins’ devices',
  'scenes.control': 'Activate scenes',
  'settings': 'Read integration settings (secrets)',
  'oauth.client': 'Read stored third-party OAuth tokens',
  'http.outbound': 'Make outbound network requests',
  'mqtt.outbound': 'Nothing: only older MQTT plugin releases declare it',
  'cache': 'Use the distributed cache',
  'storage': 'Use plugin object storage',
  'plugins.invoke': 'Invoke peer plugins',
  'users.push': 'Read/remove push devices',
  'http.endpoints': 'Expose an HTTP endpoint',
  'workloads.deploy': 'Deploy and manage sidecar workloads',
  'workloads.command': 'Send commands to its own sidecar workloads',
}

export const PERMISSION_RISK: Record<string, PermissionRisk> = {
  'devices.read': 'medium',
  'devices.control': 'high',
  'scenes.control': 'medium',
  'settings': 'high',
  'oauth.client': 'high',
  'http.outbound': 'high',
  'mqtt.outbound': 'medium',
  'cache': 'medium',
  'storage': 'medium',
  'plugins.invoke': 'medium',
  'users.push': 'high',
  'http.endpoints': 'high',
  'workloads.deploy': 'high',
  'workloads.command': 'medium',
}

export function permissionLabel(code: string): string {
  return PERMISSION_LABELS[code] ?? code
}

export function permissionRisk(code: string): PermissionRisk {
  return PERMISSION_RISK[code] ?? 'medium'
}
