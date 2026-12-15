import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { AppThemeProvider } from '../../../lib/theme-provider'
import type { WorkloadProviderInfo } from '../../../contracts/generated/workloads'
import { ProviderFeatureSupport } from './ProviderFeatureSupport'

afterEach(cleanup)

function info(features: WorkloadProviderInfo['features']): WorkloadProviderInfo {
  return { provider: 'docker', displayName: null, compiledIn: true, unavailableReason: null, features }
}

function renderSupport(value: WorkloadProviderInfo | undefined) {
  return render(
    <AppThemeProvider>
      <ProviderFeatureSupport info={value} />
    </AppThemeProvider>,
  )
}

describe('ProviderFeatureSupport', () => {
  it('groups the features by how the provider supports them', () => {
    renderSupport(
      info({
        'network.hostPort': 'supported',
        'security.appArmor': 'dependsOnInstallation',
        'health.http': 'unsupported',
        'workload.perNode': 'unsupported',
      }),
    )

    expect(within(screen.getByTestId('provider-features-supported')).getByText('Host ports')).toBeInTheDocument()
    expect(
      within(screen.getByTestId('provider-features-dependsOnInstallation')).getByText('AppArmor profile'),
    ).toBeInTheDocument()
    const fallsBack = screen.getByTestId('provider-features-unsupported')
    expect(within(fallsBack).getByText('HTTP health checks')).toBeInTheDocument()
    expect(within(fallsBack).getByText('One replica per node')).toBeInTheDocument()
  })

  it('names a feature this build has no label for by its wire name', () => {
    renderSupport(info({ 'storage.future': 'unsupported' }))
    expect(within(screen.getByTestId('provider-features-unsupported')).getByText('storage.future')).toBeInTheDocument()
  })

  it('renders nothing for a provider that reports no features', () => {
    renderSupport(info({}))
    expect(screen.queryByTestId('provider-feature-support')).not.toBeInTheDocument()
  })
})
