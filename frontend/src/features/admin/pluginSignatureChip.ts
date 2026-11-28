export type PluginSignatureChipColor = 'success' | 'warning' | 'default'

export interface PluginSignatureChipPresentation {
  label: string
  color: PluginSignatureChipColor
  title: string
}

export function pluginSignatureChip(status: string): PluginSignatureChipPresentation {
  switch (status) {
    case 'Signed':
      return {
        label: 'Signed',
        color: 'success',
        title:
          "The release is signed and the repository has a public key — the signature is verified against it at install.",
      }
    case 'Unverified':
      return {
        label: 'Unverified',
        color: 'warning',
        title:
          'The release ships a signature, but no public key is configured for this repository, so nothing has verified it. ' +
          'Installing records the plugin as unsigned and asks you to confirm. Configure the repository signing key to verify it.',
      }
    case 'Unsigned':
      return {
        label: 'Unsigned',
        color: 'default',
        title: 'The release manifest carries no signature — origin and integrity cannot be checked.',
      }
    default:
      return { label: status, color: 'default', title: `Signature status: ${status}` }
  }
}

export function pluginSignatureChipHref(status: string, repositoryId: string | undefined): string | null {
  if (status !== 'Unverified' || !repositoryId) return null
  return `/app/admin/plugin-repositories/${repositoryId}`
}
