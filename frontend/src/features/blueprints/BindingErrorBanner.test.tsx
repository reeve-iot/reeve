import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { blueprintInstallationsFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import { settleQueries } from '../../test/settle'
import { BindingErrorBanner } from './BindingErrorBanner'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('BindingErrorBanner', () => {
  it('renders nothing when there are no BindingError installations', async () => {
    const active = [blueprintInstallationsFixture[0]]
    const listed = vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue(active)

    const { container } = render(<BindingErrorBanner />)

    await waitFor(() => expect(listed).toHaveBeenCalled())
    await settleQueries(queryClient)
    expect(container).toBeEmptyDOMElement()
  })

  it('renders alert when at least one installation is in BindingError', async () => {
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue(
      blueprintInstallationsFixture,
    )

    render(<BindingErrorBanner />)

    expect(
      await screen.findByText(/blueprint installation(s)? need(s)? repair/i),
    ).toBeInTheDocument()
  })

  it('shows the blueprintId and installedVersion for each broken installation', async () => {
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([
      blueprintInstallationsFixture[1],
    ])

    render(<BindingErrorBanner />)

    expect(await screen.findByText('bp-temp-alert')).toBeInTheDocument()
    expect(await screen.findByText(/v2\.0\.0/)).toBeInTheDocument()
  })

  it('renders a Repair button for each broken installation', async () => {
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([
      blueprintInstallationsFixture[1],
    ])

    render(<BindingErrorBanner />)

    expect(await screen.findByRole('button', { name: /repair/i })).toBeInTheDocument()
  })

  it('opens the RepairBlueprintDialog when Repair is clicked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([
      blueprintInstallationsFixture[1],
    ])
    vi.spyOn(apiClient.blueprints, 'getInstallation').mockResolvedValue(
      blueprintInstallationsFixture[1],
    )
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      blueprintId: 'bp-temp-alert',
      repositoryId: blueprintInstallationsFixture[1].repositoryId,
      repositoryName: 'Official Blueprints',
      trustLevel: 'Verified',
      name: 'Temperature Alert',
      version: '2.1.0',
      tags: [],
      author: 'Reeve Team',
      description: 'Temperature alert',
      isTampered: false,
      inputsSchemaJson: null,
      hasCSharpScriptNodes: false,
      scriptNodeIds: [],
    })
    vi.spyOn(apiClient.blueprints, 'getBindingErrors').mockResolvedValue([])

    render(<BindingErrorBanner />)

    const repairButton = await screen.findByRole('button', { name: /repair/i })
    await user.click(repairButton)

    expect(await screen.findByText(/repair blueprint bindings/i)).toBeInTheDocument()
  })

  it('shows singular message for exactly one broken installation', async () => {
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([
      blueprintInstallationsFixture[1],
    ])

    render(<BindingErrorBanner />)

    expect(
      await screen.findByText(/a blueprint installation needs repair/i),
    ).toBeInTheDocument()
  })

  it('shows plural message for multiple broken installations', async () => {
    const twoErrors = [
      blueprintInstallationsFixture[1],
      { ...blueprintInstallationsFixture[1], id: 'other-id', blueprintId: 'bp-other' },
    ]
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue(twoErrors)

    render(<BindingErrorBanner />)

    expect(
      await screen.findByText(/2 blueprint installations need repair/i),
    ).toBeInTheDocument()
  })
})
