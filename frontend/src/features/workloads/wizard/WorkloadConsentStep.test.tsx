import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadConsentStep } from './WorkloadConsentStep'
import { WORKLOADS_APPROVE } from './wizardTypes'
import type {
  WorkloadWizardState,
  WorkloadWizardTarget,
  WizardStepValidity,
} from './wizardTypes'
import type {
  WorkloadConsentPreviewResponse,
  WorkloadConsentProjection,
} from '../../../contracts/generated/workloads'

const REPO_ID = '22222222-2222-2222-2222-222222222222'

function baseTarget(): WorkloadWizardTarget {
  return {
    repositoryId: REPO_ID,
    version: '1.4.0',
    seedKey: 'seed-1',
    moduleId: 'zwave',
    manifestJson: null,
  }
}

function baseState(overrides: Partial<WorkloadWizardState> = {}): WorkloadWizardState {
  return {
    deploymentConsentAcknowledged: false,
    provider: null,
    parameters: {},
    retainedRestore: {},
    ...overrides,
  }
}

function projection(overrides: Partial<WorkloadConsentProjection> = {}): WorkloadConsentProjection {
  return {
    workloadId: 'zwave-radio',
    imageRef: 'ghcr.io/reeve-iot/zwave-adapter:1.4.0',
    imageDigest: 'sha256:abc',
    registryHost: 'ghcr.io',
    crossRegistry: false,
    privileges: [],
    volumes: [],
    authorDisplayName: null,
    authorDescription: null,
    authorMdnsJustification: null,
    unsupportedPodPatch: null,
    dangerousPointers: [],
    requiresApprove: false,
    reservedParameters: [],
    ...overrides,
  }
}

function preview(
  workloads: WorkloadConsentProjection[],
  overrides: Partial<WorkloadConsentPreviewResponse> = {},
): WorkloadConsentPreviewResponse {
  return {
    ok: true,
    error: null,
    repositoryId: REPO_ID,
    version: '1.4.0',
    pluginTypeId: 'zwave',
    provider: null,
    requiresApprove: workloads.some((w) => w.requiresApprove),
    workloads,
    ...overrides,
  }
}

function stubConsent(response: WorkloadConsentPreviewResponse) {
  return vi
    .spyOn(apiClient.workloads.installPreview, 'consent')
    .mockResolvedValue(response)
}

function stubConsentReject() {
  return vi
    .spyOn(apiClient.workloads.installPreview, 'consent')
    .mockRejectedValue(new ApiError('Preview failed', 500))
}

interface Harness {
  target?: WorkloadWizardTarget
  state?: WorkloadWizardState
  userPermissions?: string[]
  patch?: (partial: Partial<WorkloadWizardState>) => void
  onValidityChange: (v: WizardStepValidity) => void
}

function renderStep(h: Harness) {
  return render(
    <WorkloadConsentStep
      target={h.target ?? baseTarget()}
      state={h.state ?? baseState()}
      patch={h.patch ?? (() => {})}
      onValidityChange={h.onValidityChange}
      userPermissions={h.userPermissions ?? []}
    />,
  )
}

function lastValidity(fn: ReturnType<typeof vi.fn>): WizardStepValidity {
  return fn.mock.calls.at(-1)![0] as WizardStepValidity
}

describe('WorkloadConsentStep — loading + fail-closed', () => {
  it('reports canAdvance:false while loading', () => {
    vi.spyOn(apiClient.workloads.installPreview, 'consent').mockReturnValue(new Promise(() => {}))
    const onValidityChange = vi.fn()
    renderStep({ onValidityChange })
    expect(lastValidity(onValidityChange).canAdvance).toBe(false)
  })

  it('FAIL-CLOSED: a rejected preview fetch reports canAdvance:false with a blockingReason', async () => {
    stubConsentReject()
    const onValidityChange = vi.fn()
    renderStep({ onValidityChange })
    await waitFor(() => {
      const v = lastValidity(onValidityChange)
      expect(v.canAdvance).toBe(false)
      expect(v.blockingReason).toBeTruthy()
    })
  })

  it('FAIL-CLOSED: an ok:false blocked preview reports canAdvance:false even when acknowledged', async () => {
    stubConsent(
      preview([], { ok: false, error: 'No provider registered', requiresApprove: false }),
    )
    const onValidityChange = vi.fn()
    renderStep({
      state: baseState({ deploymentConsentAcknowledged: true }),
      onValidityChange,
    })
    await waitFor(() => {
      const v = lastValidity(onValidityChange)
      expect(v.canAdvance).toBe(false)
      expect(v.blockingReason).toBeTruthy()
    })
  })
})

describe('WorkloadConsentStep — acknowledgement gates advance', () => {
  it('canAdvance is false until acknowledged, true once acknowledged (no privileges)', async () => {
    stubConsent(preview([projection()]))
    const onValidityChange = vi.fn()
    const patchSpy = vi.fn()

    function Host() {
      const [state, setState] = useState(baseState())
      return (
        <WorkloadConsentStep
          target={baseTarget()}
          state={state}
          patch={(partial) => {
            patchSpy(partial)
            setState((prev) => ({ ...prev, ...partial }))
          }}
          onValidityChange={onValidityChange}
          userPermissions={[]}
        />
      )
    }

    const { findByTestId } = render(<Host />)

    await findByTestId('image-provenance-zwave-radio')
    expect(lastValidity(onValidityChange).canAdvance).toBe(false)

    const user = setupUser()
    await user.click(document.querySelector('[data-testid="consent-ack"] input')! as HTMLElement)
    expect(patchSpy).toHaveBeenCalledWith({ deploymentConsentAcknowledged: true })
    await waitFor(() => expect(lastValidity(onValidityChange).canAdvance).toBe(true))
  })
})

describe('WorkloadConsentStep — approve gating (Part C)', () => {
  it('requiresApprove + user WITHOUT workloads.approve → canAdvance:false + blocking notice shown', async () => {
    stubConsent(
      preview([
        projection({
          requiresApprove: true,
          privileges: [{ code: 'privileged', label: 'Runs privileged', severity: 'danger' }],
        }),
      ]),
    )
    const onValidityChange = vi.fn()
    const { findByTestId } = renderStep({
      state: baseState({ deploymentConsentAcknowledged: true }),
      userPermissions: ['integrations.manage'],
      onValidityChange,
    })

    await findByTestId('approve-required-notice')
    expect(lastValidity(onValidityChange).canAdvance).toBe(false)
    expect(lastValidity(onValidityChange).blockingReason).toBeTruthy()
  })

  it('requiresApprove + user WITH workloads.approve + acknowledged → canAdvance:true, no notice', async () => {
    stubConsent(
      preview([
        projection({
          requiresApprove: true,
          privileges: [{ code: 'privileged', label: 'Runs privileged', severity: 'danger' }],
        }),
      ]),
    )
    const onValidityChange = vi.fn()
    const { findByTestId, queryByTestId } = renderStep({
      state: baseState({ deploymentConsentAcknowledged: true }),
      userPermissions: [WORKLOADS_APPROVE],
      onValidityChange,
    })

    await findByTestId('image-provenance-zwave-radio')
    await waitFor(() => {
      expect(lastValidity(onValidityChange).canAdvance).toBe(true)
    })
    expect(queryByTestId('approve-required-notice')).toBeNull()
  })

  it('requiresApprove + WITH approve but NOT acknowledged → canAdvance:false', async () => {
    stubConsent(preview([projection({ requiresApprove: true })]))
    const onValidityChange = vi.fn()
    renderStep({
      state: baseState({ deploymentConsentAcknowledged: false }),
      userPermissions: [WORKLOADS_APPROVE],
      onValidityChange,
    })
    await waitFor(() => expect(onValidityChange).toHaveBeenCalled())
    await waitFor(() => expect(lastValidity(onValidityChange).canAdvance).toBe(false))
  })
})

describe('WorkloadConsentStep — renders the panel', () => {
  it('renders the deployment panel with the workload image once loaded', async () => {
    stubConsent(preview([projection()]))
    const { findByTestId } = renderStep({ onValidityChange: vi.fn() })
    const imageBlock = await findByTestId('image-provenance-zwave-radio')
    expect(imageBlock).toHaveTextContent('ghcr.io/reeve-iot/zwave-adapter:1.4.0')
  })
})

function ParameterHost({
  initial,
  onValidityChange,
}: {
  initial: WorkloadWizardState
  onValidityChange: (v: WizardStepValidity) => void
}) {
  const [state, setState] = useState(initial)
  return (
    <>
      <button
        data-testid="drive-mode-operator"
        onClick={() =>
          setState((prev) => ({
            ...prev,
            parameters: { ...prev.parameters, 'network.mode': 'operatorNetwork' },
          }))
        }
      />
      <button
        data-testid="drive-provider-docker"
        onClick={() => setState((prev) => ({ ...prev, provider: 'docker' }))}
      />
      <WorkloadConsentStep
        target={baseTarget()}
        state={state}
        patch={(partial) => setState((prev) => ({ ...prev, ...partial }))}
        onValidityChange={onValidityChange}
        userPermissions={[]}
      />
    </>
  )
}

describe('WorkloadConsentStep — the consent query carries and is keyed on the parameters', () => {
  it('POSTs state.parameters with the preview (never an empty body)', async () => {
    const spy = stubConsent(preview([projection()]))
    const { findByTestId } = renderStep({
      state: baseState({ parameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan' } }),
      onValidityChange: vi.fn(),
    })
    await findByTestId('image-provenance-zwave-radio')

    expect(spy).toHaveBeenCalledWith(
      expect.objectContaining({
        repositoryId: REPO_ID,
        version: '1.4.0',
        parameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan' },
      }),
      expect.anything(),
    )
  })

  it('REFETCHES when a parameter changes (the query is keyed on state.parameters)', async () => {
    const spy = stubConsent(preview([projection()]))
    const { findByTestId, getByTestId } = render(
      <ParameterHost initial={baseState()} onValidityChange={vi.fn()} />,
    )
    await findByTestId('image-provenance-zwave-radio')
    expect(spy).toHaveBeenCalledTimes(1)

    const user = setupUser()
    await user.click(getByTestId('drive-mode-operator'))

    await waitFor(() => expect(spy).toHaveBeenCalledTimes(2))
    expect(spy.mock.calls.at(-1)![0]).toMatchObject({
      parameters: { 'network.mode': 'operatorNetwork' },
    })
  })
})

describe('WorkloadConsentStep — step 1 is provider-LESS, and that is not a block', () => {
  it('sends NO provider (the projection is the provider-INDEPENDENT declared posture)', async () => {
    const spy = stubConsent(preview([projection()]))
    const { findByTestId } = renderStep({
      state: baseState({ provider: 'docker' }),
      onValidityChange: vi.fn(),
    })
    await findByTestId('image-provenance-zwave-radio')
    expect(spy.mock.calls.at(-1)![0]).not.toHaveProperty('provider')
  })

  it('does NOT refetch when the provider changes — a provider-less answer cannot depend on it', async () => {
    const spy = stubConsent(preview([projection()]))
    const { findByTestId, getByTestId } = render(
      <ParameterHost initial={baseState()} onValidityChange={vi.fn()} />,
    )
    await findByTestId('image-provenance-zwave-radio')
    expect(spy).toHaveBeenCalledTimes(1)

    const user = setupUser()
    await user.click(getByTestId('drive-provider-docker'))
    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1))
  })

  it('is NOT blocked or errored merely because no provider is chosen yet', async () => {
    stubConsent(preview([projection({ requiresApprove: false })]))
    const onValidityChange = vi.fn()
    const { findByTestId, queryByTestId } = renderStep({
      state: baseState({ provider: null, deploymentConsentAcknowledged: true }),
      onValidityChange,
    })
    await findByTestId('consent-deployment-panel')
    expect(queryByTestId('consent-blocked')).toBeNull()
    expect(queryByTestId('consent-error')).toBeNull()
    await waitFor(() => expect(lastValidity(onValidityChange).canAdvance).toBe(true))
  })

  it('renders no applicableModes even when the projection carries reserved descriptors', async () => {
    stubConsent(
      preview([
        projection({
          reservedParameters: [
            {
              name: 'network.mode',
              type: 'Enum',
              enumValues: ['cluster', 'hostNetwork', 'operatorNetwork'],
              default: 'hostNetwork',
              hint: 'STEP1-HINT-SENTINEL',
              applicableModes: ['cluster', 'operatorNetwork'],
              providerApplicable: true,
              renderable: true,
            },
          ],
        }),
      ]),
    )
    const { findByTestId, container } = renderStep({ onValidityChange: vi.fn() })
    await findByTestId('consent-deployment-panel')
    expect(container.textContent).not.toContain('STEP1-HINT-SENTINEL')
    expect(container.textContent).not.toContain('applicableModes')
  })
})
