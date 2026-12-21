import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../../lib/theme'
import type { WorkloadFeatureDegradation } from '../../../contracts/generated/workloads'
import { WorkloadDegradations } from './WorkloadDegradations'

const calmLine = 'Reeve adjusted this automatically; you do not need to do anything.'

function degradation(overrides: Partial<WorkloadFeatureDegradation>): WorkloadFeatureDegradation {
  return {
    feature: 'health.http',
    reason: 'providerUnsupported',
    weight: 'none',
    message: 'The provider does not run HTTP health checks.',
    ...overrides,
  }
}

function renderDegradations(degradations: WorkloadFeatureDegradation[]) {
  render(
    <ThemeProvider theme={theme}>
      <WorkloadDegradations workloadId="zwave" degradations={degradations} />
    </ThemeProvider>,
  )
}

afterEach(cleanup)

describe('WorkloadDegradations', () => {
  it.each(['none', 'performance'] as const)('shows a %s degradation as a calm note that needs no action', (weight) => {
    renderDegradations([degradation({ weight })])

    const alert = screen.getByTestId('workload-degradation-health.http')
    expect(alert.className).toMatch(/Info/)
    expect(alert).toHaveTextContent('Runs differently on this provider')
    expect(alert).toHaveTextContent('The provider does not run HTTP health checks.')
    expect(alert).toHaveTextContent(calmLine)
  })

  it('shows a functional degradation as a warning that names what does not run, without the calm line', () => {
    renderDegradations([degradation({ weight: 'functional', message: 'The scan does not run.' })])

    const alert = screen.getByTestId('workload-degradation-health.http')
    expect(alert.className).toMatch(/Warning/)
    expect(alert).toHaveTextContent('Part of the workload does not run')
    expect(alert).toHaveTextContent('The scan does not run.')
    expect(alert).not.toHaveTextContent(calmLine)
  })

  it('shows a security degradation as a warning without the calm line', () => {
    renderDegradations([degradation({ weight: 'security', message: 'No user namespace.' })])

    const alert = screen.getByTestId('workload-degradation-health.http')
    expect(alert.className).toMatch(/Warning/)
    expect(alert).toHaveTextContent('Runs less isolated than declared')
    expect(alert).not.toHaveTextContent(calmLine)
  })

  it('renders two degradations that share a feature and a reason', () => {
    renderDegradations([
      degradation({ feature: 'escape.podPatch', reason: 'podPatch', message: 'Spec-time patch skipped.' }),
      degradation({ feature: 'escape.podPatch', reason: 'podPatch', message: 'Apply-time patch skipped.' }),
    ])

    const group = screen.getByTestId('workload-degradations-zwave')
    expect(within(group).getByText(/Spec-time patch skipped/)).toBeInTheDocument()
    expect(within(group).getByText(/Apply-time patch skipped/)).toBeInTheDocument()
  })
})
