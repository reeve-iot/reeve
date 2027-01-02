import { lazy, Suspense, useReducer, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import Snackbar, { type SnackbarCloseReason } from '@mui/material/Snackbar'
import Alert from '@mui/material/Alert'
import { queryKeys } from '../../lib/queryKeys'
import { BELOW_OVERLAYS_TOAST_SX } from '../../lib/toastLayer'
import { useCoveredByOverlay } from '../../lib/useCoveredByOverlay'
import { isDemoRunActive } from '../../contracts/onboardingContracts'
import type { DemoContentSeedStatusResponse } from '../../contracts/generated/ops'
import { DemoContentRunStatus } from './DemoContentRunStatus'
import { isDemoRunDismissed, rememberDemoRunDismissed } from './demoRunMemory'
import { useLatestDemoRun } from './useLatestDemoRun'
import { useOnboardingStatus } from './useOnboardingStatus'
import type { OnboardingStatusResponse } from '../../contracts/generated/ops'

const DEMO_SUCCESS_HIDE_MS = 6000

const OnboardingWizard = lazy(() =>
  import('./OnboardingWizard').then((m) => ({ default: m.OnboardingWizard })),
)

export function OnboardingMount() {
  const { data, isSuccess } = useOnboardingStatus()
  const queryClient = useQueryClient()
  const [toast, setToast] = useState<{ open: boolean; message: string }>({ open: false, message: '' })
  const [, rerender] = useReducer((count: number) => count + 1, 0)

  const demoRun = useLatestDemoRun()

  const shouldShowWizard = isSuccess && Boolean(data?.shouldShow)
  const run = demoRun.data
  const showRun =
    run !== undefined && run.state !== 'none' && (isDemoRunActive(run) || !isDemoRunDismissed(run.runId))

  function handleDemoStarted(status: DemoContentSeedStatusResponse | null) {
    if (status) {
      queryClient.setQueryData(queryKeys.demoContentLatest, status)
    } else {
      void queryClient.invalidateQueries({ queryKey: queryKeys.demoContentLatest })
    }
  }

  function dismissRun() {
    rememberDemoRunDismissed(run?.runId ?? null)
    rerender()
  }

  const [runToast, setRunToast] = useState<HTMLDivElement | null>(null)
  const runToastCovered = useCoveredByOverlay(runToast)

  function handleRunToastClose(_event: unknown, reason: SnackbarCloseReason) {
    if (reason === 'timeout') dismissRun()
  }

  return (
    <>
      {shouldShowWizard && data ? (
        <Suspense fallback={null}>
          <OnboardingWizard
            serverSuggestions={data}
            onClose={() => queryClient.setQueryData<OnboardingStatusResponse>(queryKeys.onboarding.status, (held) => held && { ...held, shouldShow: false })}
            onToast={(message) => setToast({ open: true, message })}
            onDemoStarted={handleDemoStarted}
          />
        </Suspense>
      ) : null}
      <Snackbar
        open={toast.open}
        autoHideDuration={4000}
        onClose={() => setToast({ open: false, message: '' })}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="success" onClose={() => setToast({ open: false, message: '' })}>
          {toast.message}
        </Alert>
      </Snackbar>
      <Snackbar
        ref={setRunToast}
        open={showRun}
        autoHideDuration={run?.state === 'succeeded' && !runToastCovered ? DEMO_SUCCESS_HIDE_MS : null}
        onClose={handleRunToastClose}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'right' }}
        sx={BELOW_OVERLAYS_TOAST_SX}
        data-testid="demo-content-toast"
      >
        <div>{run ? <DemoContentRunStatus status={run} onClose={dismissRun} /> : null}</div>
      </Snackbar>
    </>
  )
}
