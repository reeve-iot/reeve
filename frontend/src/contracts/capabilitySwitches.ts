import type { SystemCapabilities } from './generated/ops'

export const capabilitySwitches = {
  cSharpScripting: { capability: 'csharp-scripting', label: 'C# scripting' },
  pluginInstall: { capability: 'plugin-install', label: 'Plugin install' },
  privilegedInstall: { capability: 'privileged-install', label: 'Privileged install' },
  customRepositories: { capability: 'custom-repositories', label: 'Custom repositories' },
  workloadOperations: { capability: 'workload-operations', label: 'Workload operations' },
  hostOperations: { capability: 'host-operations', label: 'Host operations' },
  accountSelfService: { capability: 'account-self-service', label: 'Account self-service' },
  personalAccessTokens: { capability: 'personal-access-tokens', label: 'Personal access tokens' },
  userManagement: { capability: 'user-management', label: 'User management' },
  secretReveal: { capability: 'secret-reveal', label: 'Secret reveal' },
  diagnosticLogs: { capability: 'diagnostic-logs', label: 'Diagnostic logs' },
  matterPairing: { capability: 'matter-pairing', label: 'Matter pairing' },
  auditLog: { capability: 'audit-log', label: 'Audit log' },
} as const satisfies Record<keyof SystemCapabilities, { capability: string; label: string }>

export type CapabilitySwitch = keyof typeof capabilitySwitches

export const CAPABILITY_SWITCHES_SECTION = 'Managed:Capabilities'

export function capabilitySwitchSetting(key: CapabilitySwitch): string {
  return `${CAPABILITY_SWITCHES_SECTION}:${key.charAt(0).toUpperCase()}${key.slice(1)}`
}

export function capabilitySwitchNamed(capability: unknown): CapabilitySwitch | undefined {
  return (Object.keys(capabilitySwitches) as CapabilitySwitch[]).find((key) => capabilitySwitches[key].capability === capability)
}
