import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadResourceLimitsPanel } from './WorkloadResourceLimitsPanel'
import { validateResourceAxis } from './resourceQuantity'
import type { WorkloadResourcesResponse } from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '55555555-5555-5555-5555-555555555555'

function response(overrides: Partial<WorkloadResourcesResponse> = {}): WorkloadResourcesResponse {
  return {
    declared: { requestsCpu: null, requestsMemory: null, limitsCpu: '100m', limitsMemory: '256Mi' },
    overrides: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: null },
    effective: { requestsCpu: null, requestsMemory: null, limitsCpu: '100m', limitsMemory: '256Mi' },
    requestsCpuApplicable: true,
    ...overrides,
  }
}

describe('WorkloadResourceLimitsPanel — reading the posture', () => {
  it('shows the declared value as the placeholder and marks the axis as coming from the manifest', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    const field = await screen.findByTestId(`workload-resources-field-limitsCpu-${ID}`)
    expect(field).toHaveAttribute('placeholder', '100m')
    expect(field).toHaveValue('')
    expect(screen.getByTestId(`workload-resources-source-limitsCpu-${ID}`))
      .toHaveTextContent('from manifest (100m)')
  })

  it('still names the declared value on an overridden axis, which is where the comparison matters', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(
      response({
        overrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
        effective: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: '256Mi' },
      }),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    const chip = await screen.findByTestId(`workload-resources-source-limitsCpu-${ID}`)
    expect(chip).toHaveTextContent('overridden')
    expect(chip).toHaveTextContent('100m')
  })

  it('says the axis is unset when the manifest declares nothing for it', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    const chip = await screen.findByTestId(`workload-resources-source-requestsCpu-${ID}`)
    expect(chip).toHaveTextContent('not set')
    expect(chip).not.toHaveTextContent('from manifest')
  })

  it('marks an overridden axis as overridden and shows the operator value in the field', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(
      response({
        overrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
        effective: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: '256Mi' },
      }),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    expect(await screen.findByTestId(`workload-resources-field-limitsCpu-${ID}`)).toHaveValue('50m')
    expect(screen.getByTestId(`workload-resources-source-limitsCpu-${ID}`)).toHaveTextContent('overridden')
  })

  it('states that saving recreates the workload', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    expect(await screen.findByTestId(`workload-resources-recreate-note-${ID}`)).toHaveTextContent(/recreates/i)
  })

  it('hides the requests.cpu field when the provider ignores it', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(
      response({ requestsCpuApplicable: false }),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await screen.findByTestId(`workload-resources-field-limitsCpu-${ID}`)
    expect(screen.queryByTestId(`workload-resources-field-requestsCpu-${ID}`)).toBeNull()
  })

  it('still shows an ignored requests.cpu that is HOLDING a value, so it can be cleared', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(
      response({
        requestsCpuApplicable: false,
        overrides: { requestsCpu: '.5', requestsMemory: null, limitsCpu: null, limitsMemory: null },
      }),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    expect(await screen.findByTestId(`workload-resources-field-requestsCpu-${ID}`)).toBeInTheDocument()
  })
})

describe('WorkloadResourceLimitsPanel — saving', () => {
  it('sends null for an axis the operator cleared', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(
      response({
        overrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
        effective: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: '256Mi' },
      }),
    )
    const setResources = vi
      .spyOn(apiClient.workloads, 'setResources')
      .mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await user.click(await screen.findByTestId(`workload-resources-clear-limitsCpu-${ID}`))
    await user.click(screen.getByTestId(`workload-resources-save-${ID}`))

    await waitFor(() => expect(setResources).toHaveBeenCalledTimes(1))
    expect(setResources.mock.calls[0][1]).toMatchObject({ limitsCpu: null })
  })

  it('sends the typed value for an axis the operator set', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())
    const setResources = vi
      .spyOn(apiClient.workloads, 'setResources')
      .mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await user.type(await screen.findByTestId(`workload-resources-field-limitsMemory-${ID}`), '512Mi')
    await user.click(screen.getByTestId(`workload-resources-save-${ID}`))

    await waitFor(() => expect(setResources).toHaveBeenCalledTimes(1))
    expect(setResources.mock.calls[0][1]).toMatchObject({ limitsMemory: '512Mi', limitsCpu: null })
  })

  it('explains an update-intent conflict instead of showing the raw transport status', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())
    vi.spyOn(apiClient.workloads, 'setResources').mockRejectedValue(
      new ApiError('Request failed with status code 409', 409, undefined, {
        workloadInstanceId: ID,
        activeIntentId: '11111111-2222-3333-4444-555555555555',
        message: 'An update intent is active on this workload instance.',
      }),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await user.type(await screen.findByTestId(`workload-resources-field-limitsMemory-${ID}`), '512Mi')
    await user.click(screen.getByTestId(`workload-resources-save-${ID}`))

    const alert = await screen.findByTestId(`workload-resources-error-${ID}`)
    expect(alert).not.toHaveTextContent(/status code 409/i)
    expect(alert).toHaveTextContent(/update/i)
  })

  it('surfaces the backend rejection message without clearing what the operator typed', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())
    vi.spyOn(apiClient.workloads, 'setResources').mockRejectedValue(
      new ApiError('The memory limit is below the memory request.', 400),
    )

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await user.type(await screen.findByTestId(`workload-resources-field-limitsMemory-${ID}`), '512Mi')
    await user.click(screen.getByTestId(`workload-resources-save-${ID}`))

    expect(await screen.findByTestId(`workload-resources-error-${ID}`)).toHaveTextContent(
      /below the memory request/i,
    )
    expect(screen.getByTestId(`workload-resources-field-limitsMemory-${ID}`)).toHaveValue('512Mi')
  })

  it('refuses an obviously invalid value client-side and never calls the backend', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())
    const setResources = vi
      .spyOn(apiClient.workloads, 'setResources')
      .mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage />)

    await user.type(await screen.findByTestId(`workload-resources-field-limitsMemory-${ID}`), '64 MB')
    await user.click(screen.getByTestId(`workload-resources-save-${ID}`))

    expect(await screen.findByTestId(`workload-resources-error-${ID}`)).toBeInTheDocument()
    expect(setResources).not.toHaveBeenCalled()
  })

  it('offers no editing affordance without the manage permission', async () => {
    vi.spyOn(apiClient.workloads, 'resources').mockResolvedValue(response())

    wrap(<WorkloadResourceLimitsPanel id={ID} canManage={false} />)

    await screen.findByTestId(`workload-resources-panel-${ID}`)
    expect(screen.queryByTestId(`workload-resources-save-${ID}`)).toBeNull()
  })
})

describe('validateResourceAxis — the client mirror of the strict backend gate', () => {
  it.each(['100m', '250m', '1', '1.5', '64'])('accepts the cpu value %s', (value) => {
    expect(validateResourceAxis('limitsCpu', value)).toBeNull()
  })

  it.each(['0.0005', '1e3', '.5', '128Mi', '0', '-1', 'abc', '65'])(
    'rejects the cpu value %s',
    (value) => {
      expect(validateResourceAxis('limitsCpu', value)).not.toBeNull()
    },
  )

  it.each(['64Mi', '256Mi', '1.5Gi', '256M', '6Mi'])('accepts the memory value %s', (value) => {
    expect(validateResourceAxis('limitsMemory', value)).toBeNull()
  })

  it.each(['512m', '128Ki', '2Ti', '1e3', '.5', 'abc', '64 MB', '0', '-1'])(
    'rejects the memory value %s',
    (value) => {
      expect(validateResourceAxis('limitsMemory', value)).not.toBeNull()
    },
  )

  it('treats a blank value as the ABSENCE of an override, not an error', () => {
    expect(validateResourceAxis('limitsMemory', '')).toBeNull()
    expect(validateResourceAxis('limitsCpu', '   ')).toBeNull()
  })
})
