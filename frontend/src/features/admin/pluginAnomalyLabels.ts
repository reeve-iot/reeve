import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { hostsAnomalyText } from './pluginConfigHosts'

export const ANOMALY_CODE_LABELS: Record<string, string> = {
  signing_key_changed: 'Signing key changed',
  signature_dropped: 'Signature dropped',
  plugin_type_id_changed: 'Plugin type ID changed',
  signed_by_changed: 'Signer changed',
  dll_name_changed: 'DLL file name changed',
  executable_name_changed: 'Executable file name changed',
  capability_broadened: 'Permissions broadened',
  hosts_changed: 'Asks for new network hosts',
  device_types_need_choice: 'Device types need your choice',
  required_permissions_missing: 'Needs a permission not granted',
  unsigned_install: 'Unsigned plugin install',
  code_changed_same_version: 'Code changed without a version bump',
  source_repository_changed: 'Installed from another repository',
  update_rolled_back: 'Update rolled back repeatedly',
  update_rollback_failed: 'Update rollback failed',
  target_framework_unsupported: 'Needs a newer .NET runtime',
  pool_python_unfit: 'No fitting Python in the pool',
  container_source_differs: 'Containers run from another repository',
  runtime_identifier_unsupported: 'Not built for the platform of this host',
  sdk_too_old: 'Needs a newer Reeve backend',
  sdk_major_mismatch: 'Built for another Reeve SDK generation',
  sdk_floor_missing: 'Does not declare the Reeve SDK it needs',
}

export function hostHoldText(curedByUpgrade: boolean): string {
  return curedByUpgrade
    ? 'This version needs a newer backend. It is taken automatically once the backend is upgraded.'
    : 'No upgrade of this backend runs this version. Reject it, or wait for a release of the plugin that this Reeve can run.'
}

export function deviceTypeChoiceText(anomalies: readonly { code: string; previous?: string | null }[]): string | null {
  const hold = anomalies.find((a) => a.code === 'device_types_need_choice')
  if (!hold) return null
  return hold.previous == null
    ? 'The installed version’s requested device types cannot be read, so this version cannot be approved. Update the plugin manually and choose its device types.'
    : 'This version cannot keep the device types the installed version was granted, so it cannot be approved. Update the plugin manually and choose its device types, or grant one of the installed version’s device types and the next check applies it.'
}

export function pythonHoldText(anomalies: readonly { code: string }[]): string | null {
  if (!anomalies.some((a) => a.code === 'pool_python_unfit')) return null
  return anomalies.length === 1
    ? 'This version waits for a Python it runs on, for the reason below. Once the pool has one, the next check installs the update by itself.'
    : 'This version waits for a Python it runs on, for the reason below. Once the pool has one, you can approve the rest here after the next check.'
}

export function anomalyValueText(code: string, value: string | null | undefined, configFields?: readonly PluginConfigFieldResponse[]): string {
  if (value == null) return '—'
  return code === 'hosts_changed' ? hostsAnomalyText(value, configFields) : value
}
