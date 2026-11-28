import type { WorkloadManagedSecret } from '../../../contracts/generated/workloads'

export function managedSecretFor(secrets: WorkloadManagedSecret[], field: string): WorkloadManagedSecret | null {
  return secrets.find((secret) => secret.field === field) ?? null
}

export function managedSecretText(secret: WorkloadManagedSecret): string {
  if (secret.form === 'file') {
    return `Declared: from file ${secret.reference ?? ''}`.trim()
  }
  if (secret.form === 'reference') {
    return `Declared: from reference ${secret.reference ?? ''}`.trim()
  }
  return 'Declared: set inline'
}
