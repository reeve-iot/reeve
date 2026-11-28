import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { triggerTypesFixture, workflowsFixture, automationFoldersFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import { AutomationForm } from './AutomationForm'
import { SunTriggerForm } from './SunTriggerForm'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { featureKeys } from '../../contracts/featureKeys'

function getComboboxAt(index: number) {
  return screen.getAllByRole('combobox')[index]
}

function mockHome(latitude: number | null, longitude: number | null, hasLocation = latitude !== null && longitude !== null) {
  return vi.spyOn(apiClient.home, 'get').mockResolvedValue({
    id: '11111111-1111-4111-8111-111111111111',
    name: 'Home',
    latitude,
    longitude,
    hasLocation,
    radiusMeters: 100,
    createdAtUtc: '2026-01-01T00:00:00Z',
  })
}

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('SunTriggerForm', () => {
  it('renders event and offset fields when Sun trigger type is selected', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    mockHome(52.2297, 21.0122)

    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={() => {}}
      />,
    )

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Sun Trigger' }))

    expect(await screen.findByLabelText(/sun event/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/offset \(minutes\)/i)).toBeInTheDocument()
  })

  it('submits Sun trigger with default Sunrise and zero offset', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    mockHome(52.2297, 21.0122)

    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Sunrise automation')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Sun Trigger' }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(
        expect.objectContaining({
          name: 'Sunrise automation',
          workflowId: workflowsFixture[0].id,
          triggers: [
            {
              triggerTypeId: 'Sun',
              configurationJson: JSON.stringify({ event: 'Sunrise', offsetMinutes: 0 }),
            },
          ],
        }),
      )
    })
  })

  it('submits Sun trigger with Sunset event and custom offset', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    mockHome(52.2297, 21.0122)

    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Sunset automation')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Sun Trigger' }))

    await user.click(await screen.findByLabelText(/sun event/i))
    await user.click(await screen.findByRole('option', { name: 'Sunset' }))

    const offsetInput = screen.getByLabelText(/offset \(minutes\)/i)
    await user.clear(offsetInput)
    await user.type(offsetInput, '-30')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(
        expect.objectContaining({
          triggers: [
            {
              triggerTypeId: 'Sun',
              configurationJson: JSON.stringify({ event: 'Sunset', offsetMinutes: -30 }),
            },
          ],
        }),
      )
    })
  })

  it('warns when the home has no location', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    mockHome(null, null)

    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={() => {}}
      />,
    )

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Sun Trigger' }))

    expect(await screen.findByText(/won't fire until your home's location is set/i)).toBeInTheDocument()
  })

  it.each([
    ['Warsaw', 52.2297, 21.0122],
    ['zero latitude and longitude', 0, 0],
  ])('does not warn when the home has a location (%s)', async (_place, latitude, longitude) => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    mockHome(latitude, longitude)

    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={() => {}}
      />,
    )

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Sun Trigger' }))

    expect(await screen.findByLabelText(/sun event/i)).toBeInTheDocument()
    expect(screen.queryByText(/won't fire until your home's location is set/i)).not.toBeInTheDocument()
  })

  it('does not warn when the home has a location the caller may not see', async () => {
    mockHome(null, null, true)

    render(<SunTriggerForm configurationJson={JSON.stringify({ event: 'Sunset', offsetMinutes: 0 })} onChange={() => {}} />)

    expect(await screen.findByLabelText(/sun event/i)).toBeInTheDocument()
    await waitFor(() => expect(queryClient.getQueryData(queryKeys.home)).toBeDefined())
    expect(screen.queryByText(/won't fire until your home's location is set/i)).not.toBeInTheDocument()
  })

  it.each([
    ['a stored numeric string', '-15'],
    ['a stored number', -15],
  ])('shows %s offset and saves it back as a number', async (_kind, stored) => {
    mockHome(52.2297, 21.0122)
    const onChange = vi.fn()

    render(<SunTriggerForm configurationJson={JSON.stringify({ event: 'Sunset', offsetMinutes: stored })} onChange={onChange} />)

    expect(await screen.findByLabelText(/offset \(minutes\)/i)).toHaveValue(-15)
    expect(JSON.parse(onChange.mock.calls.at(-1)![0] as string)).toEqual({ event: 'Sunset', offsetMinutes: -15 })
  })

  it('names the deployment configuration, not Home settings, when a managed home has no coordinates', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] }),
    })
    mockHome(null, null)

    render(<SunTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(await screen.findByText(/won't fire until your home's location is set/i)).toHaveTextContent(/deployment configuration/i)
    expect(screen.queryByText(/home settings/i)).not.toBeInTheDocument()
  })
})
