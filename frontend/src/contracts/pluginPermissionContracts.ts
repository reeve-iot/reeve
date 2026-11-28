export const PLUGIN_PERMISSION_CODES = [
  'devices.read',
  'devices.control',
  'scenes.control',
  'settings',
  'oauth.client',
  'http.outbound',
  'mqtt.outbound',
  'cache',
  'storage',
  'plugins.invoke',
  'users.push',
  'http.endpoints',
  'workloads.deploy',
  'workloads.command',
  'devices.events.write',
] as const

export type PluginPermissionCode = (typeof PLUGIN_PERMISSION_CODES)[number]
