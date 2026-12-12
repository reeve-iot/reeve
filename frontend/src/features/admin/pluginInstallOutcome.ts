import { ApiError } from '../../lib/http'
import { pluginUpdateAnomalySchema, type PluginUpdateAnomaly } from '../../contracts/generated/plugins'

export function confirmationAnomaliesOf(error: unknown): PluginUpdateAnomaly[] | null {
  if (
    error instanceof ApiError && error.status === 409 &&
    error.data !== null && typeof error.data === 'object'
  ) {
    const body = error.data as Record<string, unknown>
    if (body.reason === 'requires_confirmation' && Array.isArray(body.anomalies)) {
      return body.anomalies
        .map((item: unknown) => pluginUpdateAnomalySchema.safeParse(item))
        .filter((r): r is { success: true; data: PluginUpdateAnomaly } => r.success)
        .map((r) => r.data)
    }
  }
  return null
}

export function isRequiresConfirmationError(error: unknown): boolean {
  return (
    error instanceof ApiError &&
    error.status === 409 &&
    error.data !== null &&
    typeof error.data === 'object' &&
    (error.data as Record<string, unknown>).reason === 'requires_confirmation'
  )
}

export interface InstallOutcomeSetters {
  setHostUpgradeReason: (reason: string) => void
  setArtifactRejectedReason: (reason: string) => void
  setRestartSnackbarOpen: (open: boolean) => void
}

export function reportInstallOutcome(
  outcome: { hostUpgradeReason?: string | null; artifactRejectedReason?: string | null; requiresRestart?: boolean },
  setters: InstallOutcomeSetters,
) {
  if (outcome.hostUpgradeReason) {
    setters.setHostUpgradeReason(outcome.hostUpgradeReason)
  } else if (outcome.artifactRejectedReason) {
    setters.setArtifactRejectedReason(outcome.artifactRejectedReason)
  } else if (outcome.requiresRestart) {
    setters.setRestartSnackbarOpen(true)
  }
}
