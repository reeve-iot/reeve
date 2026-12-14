import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { workloadProviderSchema } from '../../contracts/workloadProvider'
import type { WorkloadProviderName } from '../workloads/wizard/wizardTypes'

export function manifestDeclaredParameterNames(manifest: PluginManifest | null): string[] {
  const deployment = (manifest as { deployment?: unknown } | null)?.deployment
  if (!deployment || typeof deployment !== 'object') return []
  const workloads = (deployment as { workloads?: unknown }).workloads
  if (!Array.isArray(workloads)) return []
  const names: string[] = []
  for (const workload of workloads) {
    const parameters = (workload as { parameters?: unknown } | null)?.parameters
    if (!Array.isArray(parameters)) continue
    for (const entry of parameters) {
      const name = (entry as { name?: unknown } | null)?.name
      if (typeof name === 'string' && name.length > 0) names.push(name)
    }
  }
  return names
}

export const RESERVED_UPDATE_PREFILL_PARAMETER_NAMES: readonly string[] = [
  'network.mode',
  'network.attachments',
  'security.userNamespace',
  'security.appArmorProfile',
  'security.runAsUser',
  'security.runAsGroup',
  'security.fsGroup',
  'security.readOnlyRootFilesystem',
]

const USER_NAMESPACE_PARAMETER = 'security.userNamespace'
const APPARMOR_PROFILE_PARAMETER = 'security.appArmorProfile'

const RESERVED_UPDATE_PREFILL_KEYS = new Set(RESERVED_UPDATE_PREFILL_PARAMETER_NAMES)

function isSkippedPrefillKey(key: string, provider: WorkloadProviderName | null, declared: ReadonlySet<string>): boolean {
  if (key === USER_NAMESPACE_PARAMETER && provider !== null && provider !== 'kubernetes') return true
  if (key === APPARMOR_PROFILE_PARAMETER && provider === 'manual') return true
  return !declared.has(key) && !RESERVED_UPDATE_PREFILL_KEYS.has(key)
}

function mergePrefillValue(
  merged: Record<string, string | null>,
  disputed: Set<string>,
  key: string,
  value: string | null,
) {
  if (!Object.hasOwn(merged, key)) {
    merged[key] = value
  } else if (merged[key] !== value) {
    disputed.add(key)
  }
}

export function computeUpdatePrefillParameters(
  manifest: PluginManifest | null,
  instances: ReadonlyArray<{ provider?: string | null; resolvedParameters?: Record<string, string | null> | null }>,
): Record<string, string | null> {
  const declared = new Set(manifestDeclaredParameterNames(manifest))
  const provider = computeUpdatePrefillProvider(instances)
  const merged: Record<string, string | null> = {}
  const disputed = new Set<string>()
  for (const instance of instances) {
    for (const [key, value] of Object.entries(instance.resolvedParameters ?? {})) {
      if (isSkippedPrefillKey(key, provider, declared)) continue
      mergePrefillValue(merged, disputed, key, value)
    }
  }
  for (const key of disputed) delete merged[key]
  if (disputed.has('network.mode') || disputed.has('network.attachments')) {
    delete merged['network.mode']
    delete merged['network.attachments']
  }
  return merged
}

export function toWorkloadProviderName(value: unknown): WorkloadProviderName | null {
  if (typeof value !== 'string') return null
  const parsed = workloadProviderSchema.safeParse(value.toLowerCase())
  return parsed.success ? parsed.data : null
}

export function computeUpdatePrefillProvider(
  instances: ReadonlyArray<{ provider?: string | null }>,
): WorkloadProviderName | null {
  let agreed: WorkloadProviderName | null = null
  for (const instance of instances) {
    const raw = instance.provider
    if (raw === null || raw === undefined || raw === '') continue
    const provider = toWorkloadProviderName(raw)
    if (provider === null) return null
    if (agreed !== null && agreed !== provider) return null
    agreed = provider
  }
  return agreed
}
