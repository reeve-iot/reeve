import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { AdoptWorkloadDialog } from './AdoptWorkloadDialog'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DETECT_URL = '/api/workloads/adoption'
const LABEL = 'matter-hub-01'
const ADOPT_URL = `/api/workloads/adoption/${LABEL}/adopt`

function candidatesResponse() {
  return [
    {
      instanceLabel: LABEL,
      class: 'ManualManaged',
      installationLabel: 'other-install',
      resources: [
        { kind: 0, name: 'reeve-wl-matter', image: 'ghcr.io/acme/matter:1.2.3', isPersistentVolumeClaim: false },
        { kind: 4, name: 'reeve-wl-matter-data', image: null, isPersistentVolumeClaim: true },
      ],
    },
  ]
}

function wrap(canApprove: boolean) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <AdoptWorkloadDialog open onClose={() => {}} canApprove={canApprove} />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('AdoptWorkloadDialog', () => {
  it('detects candidates, reviews resources, and adopts on the happy path', async () => {
    server.use(
      http.get(DETECT_URL, () => HttpResponse.json(candidatesResponse())),
      http.post(ADOPT_URL, () =>
        HttpResponse.json({
          outcome: 'Adopted',
          adoptedObjectNames: ['reeve-wl-matter'],
          adoptedPvcNames: ['reeve-wl-matter-data'],
          failures: [],
        }),
      ),
    )
    const user = setupUser()
    wrap(true)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))

    const resources = await screen.findByTestId('adopt-detected-resources')
    expect(resources).toHaveTextContent('reeve-wl-matter')
    expect(resources).toHaveTextContent('ghcr.io/acme/matter:1.2.3')
    expect(resources).toHaveTextContent(/PVC/)

    expect((screen.getByTestId('adopt-expected-pvcs').querySelector('textarea') as HTMLTextAreaElement).value)
      .toContain('reeve-wl-matter-data')

    await user.click(screen.getByTestId('adopt-confirm'))

    expect(await screen.findByTestId('adopt-success')).toHaveTextContent(/adopted 1 object/i)
  })

  it('surfaces EvidenceNotVerified failures inline on a 400 (a name match is not evidence)', async () => {
    server.use(
      http.get(DETECT_URL, () => HttpResponse.json(candidatesResponse())),
      http.post(ADOPT_URL, () =>
        HttpResponse.json(
          {
            outcome: 'EvidenceNotVerified',
            failures: [
              'Deployment reeve-wl-matter runs image ghcr.io/acme/matter:9.9.9, expected ghcr.io/acme/matter:1.2.3',
              'PVC reeve-wl-matter-data not found in candidate',
            ],
          },
          { status: 400 },
        ),
      ),
    )
    const user = setupUser()
    wrap(true)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))
    await user.click(screen.getByTestId('adopt-confirm'))

    const failures = await screen.findByTestId('adopt-evidence-failures')
    expect(failures).toHaveTextContent(/did not verify/i)
    expect(failures).toHaveTextContent(/expected ghcr.io\/acme\/matter:1.2.3/)
    expect(failures).toHaveTextContent(/not found in candidate/)
    expect(screen.queryByTestId('adopt-success')).not.toBeInTheDocument()
  })

  it('disables the confirm and shows the switched-off notice while privileged install is off', async () => {
    server.use(http.get(DETECT_URL, () => HttpResponse.json(candidatesResponse())))
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['workloads.approve'], ['Administrator'], { matterBridge: true, managedFeatures: [], privilegedInstall: false }),
    })
    const user = setupUser()

    try {
      wrap(true)
      await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))

      expect(screen.getByTestId('adopt-confirm')).toBeDisabled()
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })

  it('disables the confirm without workloads.approve and explains why', async () => {
    server.use(http.get(DETECT_URL, () => HttpResponse.json(candidatesResponse())))
    const user = setupUser()
    wrap(false)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))

    expect(screen.getByTestId('adopt-confirm')).toBeDisabled()
    expect(screen.getByTestId('adopt-requires-approve')).toHaveTextContent(/workloads\.approve/i)
  })
})
