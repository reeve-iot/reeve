import type { InstallPluginFromRepositoryResponse, PluginConfigFieldResponse } from '../../contracts/generated/plugins'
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

export interface PluginInstallDialogProps {
  open: boolean
  seedKey: string | null
  repositoryId: string
  version: string | null
  manifestJson: string | null
  sha256?: string | null
  updateForInstanceId?: string | null
  alreadyInstalled?: boolean
  updateForInstanceName?: string
  updateForInstanceEnabled?: boolean
  currentVersion?: string | null
  installedVersion?: string | null
  sourceSwitchFrom?: string | null
  title?: string
  onClose: () => void
  onInstalled?: (response: InstallPluginFromRepositoryResponse) => void
}

export interface InstallIdentityInputs {
  isUpdate: boolean
  updateForInstanceName: string | undefined
  updateForInstanceEnabled: boolean | undefined
  displayName: string
  isEnabled: boolean
  manifest: PluginManifest | null
  version: string
  configFieldCount: number
  configDirty: boolean
  alreadyInstalled?: boolean
}

export interface InstallIdentity {
  displayName: string
  isEnabled: boolean
  includeConfig: boolean
}

export function resolveInstallIdentity({
  isUpdate,
  updateForInstanceName,
  updateForInstanceEnabled,
  displayName,
  isEnabled,
  manifest,
  version,
  configFieldCount,
  configDirty,
  alreadyInstalled = false,
}: InstallIdentityInputs): InstallIdentity {
  return {
    displayName: isUpdate
      ? (updateForInstanceName ?? '')
      : (displayName.trim() || manifest?.displayName || version),
    isEnabled: isUpdate ? (updateForInstanceEnabled ?? false) : isEnabled,
    includeConfig: configFieldCount > 0 && (isUpdate ? configDirty : !alreadyInstalled),
  }
}
