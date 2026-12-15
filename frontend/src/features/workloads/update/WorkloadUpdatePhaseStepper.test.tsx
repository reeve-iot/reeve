import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { WorkloadUpdatePhaseStepper } from './WorkloadUpdatePhaseStepper'
import type { WorkloadUpdateIntentResponse } from '../../../contracts/generated/workloads'

afterEach(cleanup)

function intent(overrides: Partial<WorkloadUpdateIntentResponse> = {}): WorkloadUpdateIntentResponse {
  return {
    id: '44444444-4444-4444-4444-444444444444',
    pluginInstanceId: '22222222-2222-2222-2222-222222222222',
    fromVersion: '1.0.0',
    walkFault: null,
    walkFaultSinceUtc: null,
    toVersion: '2.0.0',
    phase: 'HealthGate',
    currentStage: 'HealthGate',
    direction: 'Forward',
    outcome: 'InProgress',
    isTerminal: false,
    error: null,
    createdAtUtc: '2026-07-08T10:00:00Z',
    phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
    completedAtUtc: null,
    pointOfNoReturn: null,
    fromDigests: {},
    toDigests: {},
    steps: [],
    evidence: null,
    ...overrides,
  }
}

function renderStepper(i: WorkloadUpdateIntentResponse) {
  return render(
    <AppThemeProvider>
      <WorkloadUpdatePhaseStepper intent={i} />
    </AppThemeProvider>,
  )
}

describe('WorkloadUpdatePhaseStepper', () => {
  it('marks phases before the current one done, the current one active, later ones pending', () => {
    renderStepper(intent({ phase: 'HealthGate' }))

    const stepper = screen.getByTestId('update-phase-stepper')
    expect(within(stepper).getByTestId('phase-StagingParams')).toHaveAttribute('data-done', 'true')
    expect(within(stepper).getByTestId('phase-ApplyingSidecar')).toHaveAttribute('data-done', 'true')
    expect(within(stepper).getByTestId('phase-HealthGate')).toHaveAttribute('data-active', 'true')
    expect(within(stepper).getByTestId('phase-SwappingModule')).toHaveAttribute('data-active', 'false')
    expect(within(stepper).getByTestId('phase-SwappingModule')).toHaveAttribute('data-done', 'false')
  })

  it('marks all phases done for a Completed terminal intent', () => {
    renderStepper(intent({ phase: 'Completed', isTerminal: true, completedAtUtc: '2026-07-08T10:05:00Z' }))

    const stepper = screen.getByTestId('update-phase-stepper')
    for (const phase of ['StagingParams', 'ApplyingSidecar', 'HealthGate', 'SwappingModule', 'Completed']) {
      expect(within(stepper).getByTestId(`phase-${phase}`)).toHaveAttribute('data-done', 'true')
    }
  })

  it('does NOT mark the happy-path phases done during a non-terminal RollingBack', () => {
    renderStepper(intent({ phase: 'RollingBack', isTerminal: false }))

    const stepper = screen.getByTestId('update-phase-stepper')
    for (const phase of ['StagingParams', 'ApplyingSidecar', 'HealthGate', 'SwappingModule', 'Completed']) {
      expect(within(stepper).getByTestId(`phase-${phase}`)).toHaveAttribute('data-done', 'false')
      expect(within(stepper).getByTestId(`phase-${phase}`)).toHaveAttribute('data-active', 'false')
    }
  })

  it('renders per-workload step rows with their state', () => {
    renderStepper(
      intent({
        steps: [
          {
            workloadId: 'coordinator',
            step: 'SwappingModule',
            state: 'Running',
            progress: '0/1',
            message: 'in progress',
            appliedSpecHash: null,
            degradations: [],
            updatedAtUtc: '2026-07-08T10:02:00Z',
          },
        ],
      }),
    )

    const row = screen.getByTestId('update-step-coordinator')
    expect(row).toHaveTextContent('SwappingModule')
    expect(row).toHaveTextContent('Running')
  })
})
