import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { WorkloadAggregateHealth } from './WorkloadAggregateHealth'
import type { WorkloadPluginHealth } from '../../../contracts/generated/workloads'

afterEach(cleanup)

function wrap(ui: React.ReactElement) {
  return render(<AppThemeProvider>{ui}</AppThemeProvider>)
}

const MODULE_INSTANCE_ID = '11111111-1111-1111-1111-111111111111'

function health(overrides: Partial<WorkloadPluginHealth>): WorkloadPluginHealth {
  return {
    pluginInstanceId: MODULE_INSTANCE_ID,
    aggregateState: 'Healthy',
    anySuspended: false,
    ...overrides,
  }
}

describe('WorkloadAggregateHealth — Suspended is a separate chip', () => {
  it('renders the aggregate state chip AND a separate Suspended chip when a Failed workload coexists with a suspended one', () => {
    wrap(<WorkloadAggregateHealth health={health({ aggregateState: 'Failed', anySuspended: true })} />)

    const aggregate = screen.getByTestId('workload-aggregate-state')
    expect(aggregate).toHaveTextContent('Failed')

    const suspended = screen.getByTestId('workload-aggregate-suspended')
    expect(suspended).toHaveTextContent(/suspended/i)

    expect(aggregate).not.toHaveTextContent(/suspended/i)
  })

  it('does not render a Suspended chip when nothing is suspended', () => {
    wrap(<WorkloadAggregateHealth health={health({ aggregateState: 'Healthy', anySuspended: false })} />)

    expect(screen.getByTestId('workload-aggregate-state')).toHaveTextContent('Healthy')
    expect(screen.queryByTestId('workload-aggregate-suspended')).toBeNull()
  })

  it('shows a Suspended chip and a no-active-state placeholder when everything is suspended (aggregateState null)', () => {
    wrap(<WorkloadAggregateHealth health={health({ aggregateState: null, anySuspended: true })} />)

    expect(screen.getByTestId('workload-aggregate-suspended')).toHaveTextContent(/suspended/i)
    const aggregate = screen.getByTestId('workload-aggregate-state')
    expect(aggregate).not.toHaveTextContent(/healthy/i)
  })
})
