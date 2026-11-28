export type RepositoryTrustLevel = 'Verified' | 'Community' | 'Local'

export const REPOSITORY_TRUST_LABELS: Record<RepositoryTrustLevel, string> = {
  Verified: 'Trusted',
  Community: 'Community',
  Local: 'Local',
}

const REPOSITORY_TRUST_COLORS: Record<RepositoryTrustLevel, 'success' | 'warning' | 'default'> = {
  Verified: 'success',
  Community: 'warning',
  Local: 'default',
}

function isRepositoryTrustLevel(level: string): level is RepositoryTrustLevel {
  return Object.hasOwn(REPOSITORY_TRUST_LABELS, level)
}

export function repositoryTrustLabel(level: string): string {
  return isRepositoryTrustLevel(level) ? REPOSITORY_TRUST_LABELS[level] : level
}

export function repositoryTrustColor(level: string): 'success' | 'warning' | 'default' {
  return isRepositoryTrustLevel(level) ? REPOSITORY_TRUST_COLORS[level] : 'default'
}
