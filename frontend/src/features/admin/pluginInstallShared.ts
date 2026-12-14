import type {
  InstallPluginFromRepositoryResponse,
  PluginConfigFieldResponse,
  PluginMarketplaceDetail,
  PluginMarketplaceInstance,
} from '../../contracts/generated/plugins'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'

export function parseManifest(raw: string | null): PluginManifest | null {
  if (!raw) return null
  try {
    return JSON.parse(raw) as PluginManifest
  } catch {
    return null
  }
}

export function manifestHasDeployment(manifest: PluginManifest | null): boolean {
  const deployment = (manifest as { deployment?: unknown } | null)?.deployment
  return !!deployment && typeof deployment === 'object' && !Array.isArray(deployment)
}

export function manifestConfigSchema(manifest: PluginManifest | null): PluginConfigFieldResponse[] {
  const raw = (manifest as { configSchema?: unknown } | null)?.configSchema
  if (!Array.isArray(raw)) return []
  return raw
    .map((entry): PluginConfigFieldResponse | null => {
      if (!entry || typeof entry !== 'object') return null
      const f = entry as Record<string, unknown>
      if (typeof f.name !== 'string' || f.name.length === 0) return null
      return {
        name: f.name,
        label: typeof f.label === 'string' ? f.label : f.name,
        type: typeof f.type === 'string' ? f.type : 'text',
        required: f.required === true,
        sensitive: f.sensitive === true,
        defaultValue: typeof f.defaultValue === 'string' ? f.defaultValue : null,
        description: typeof f.description === 'string' ? f.description : null,
      }
    })
    .filter((f): f is PluginConfigFieldResponse => f !== null)
}

export type InstallTarget =
  | { kind: 'install' }
  | { kind: 'changeVersion'; instance: PluginMarketplaceInstance | null }

export function installTargetOf(detail: PluginMarketplaceDetail): InstallTarget {
  if (detail.isInstalled) return { kind: 'changeVersion', instance: detail.installedInstances[0] ?? null }
  if (detail.installedFrom) return { kind: 'changeVersion', instance: detail.installedFrom.instances[0] ?? null }
  return { kind: 'install' }
}

export function instanceOf(target: InstallTarget): PluginMarketplaceInstance | null {
  return target.kind === 'changeVersion' ? target.instance : null
}

export interface PluginInstallDialogProps {
  open: boolean
  seedKey: string | null
  repositoryId: string
  version: string | null
  manifestJson: string | null
  sha256?: string | null
  target: InstallTarget
  currentVersion?: string | null
  installedVersion?: string | null
  sourceSwitchFrom?: string | null
  title?: string
  onClose: () => void
  onInstalled?: (response: InstallPluginFromRepositoryResponse) => void
}

export interface InstallIdentityInputs {
  target: InstallTarget
  displayName: string
  isEnabled: boolean
  manifest: PluginManifest | null
  version: string
  configFieldCount: number
  configDirty: boolean
}

export interface InstallIdentity {
  displayName: string
  isEnabled: boolean
  includeConfig: boolean
}

export function resolveInstallIdentity({
  target,
  displayName,
  isEnabled,
  manifest,
  version,
  configFieldCount,
  configDirty,
}: InstallIdentityInputs): InstallIdentity {
  const instance = instanceOf(target)
  if (instance !== null) {
    return {
      displayName: instance.displayName,
      isEnabled: instance.isEnabled,
      includeConfig: configFieldCount > 0 && configDirty,
    }
  }
  return {
    displayName: displayName.trim() || manifest?.displayName || version,
    isEnabled,
    includeConfig: configFieldCount > 0 && target.kind === 'install',
  }
}
