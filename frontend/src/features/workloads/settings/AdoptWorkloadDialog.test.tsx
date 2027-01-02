import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { AdoptWorkloadDialog } from './AdoptWorkloadDialog'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { changesFrom } from '../../../test/changes'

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

function foreignCandidate() {
  return { ...candidatesResponse()[0], class: 'ForeignInstallation' }
}

let qc: QueryClient

function wrap(canApprove: boolean) {
  qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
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

  it('says that a workload of another installation is removed and how its volumes are restored', async () => {
    let adopted = false
    server.use(
      http.get(DETECT_URL, () => HttpResponse.json(adopted ? [] : [foreignCandidate()])),
      http.post(ADOPT_URL, () => {
        adopted = true
        return HttpResponse.json({
          outcome: 'Adopted',
          adoptedObjectNames: [],
          adoptedPvcNames: ['reeve-wl-matter-data'],
          removedObjectNames: ['reeve-wl-matter', 'reeve-wl-matter'],
          failures: [],
        })
      }),
    )
    const user = setupUser()
    wrap(true)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))
    expect(screen.getByTestId('adopt-foreign-notice')).toHaveTextContent(/removes this workload .* keeps its volumes/i)

    await user.click(screen.getByTestId('adopt-confirm'))

    const success = await screen.findByTestId('adopt-success')
    expect(success).toHaveTextContent('Removed: reeve-wl-matterKept volume claims: reeve-wl-matter-data')
    expect(success).toHaveTextContent(/restore previous data/i)

    await changesFrom(qc)('Workload')
    await user.click(screen.getByRole('button', { name: /back to candidates/i }))
    expect(await screen.findByTestId('adopt-no-candidates')).toBeInTheDocument()
  })

  it('promises no volumes when a workload of another installation has none', async () => {
    const candidate = foreignCandidate()
    server.use(
      http.get(DETECT_URL, () =>
        HttpResponse.json([
          { ...candidate, resources: candidate.resources.filter((r) => !r.isPersistentVolumeClaim) },
        ]),
      ),
    )
    const user = setupUser()
    wrap(true)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))

    expect(screen.getByTestId('adopt-foreign-notice')).toHaveTextContent(/no volumes to keep/i)
  })

  it('repeats an adoption that did not finish with evidence of what is left', async () => {
    const candidate = foreignCandidate()
    const evidence: Array<{ expectedImage?: string; expectedPvcNames?: string[] }> = []
    server.use(
      http.get(DETECT_URL, () => {
        const left = candidate.resources.filter((r) => r.isPersistentVolumeClaim)
        return HttpResponse.json([evidence.length > 0 ? { ...candidate, resources: left } : candidate])
      }),
      http.post(ADOPT_URL, async ({ request }) => {
        evidence.push((await request.json()) as { expectedImage?: string; expectedPvcNames?: string[] })
        if (evidence.length > 1) {
          return HttpResponse.json({ outcome: 'Adopted', adoptedPvcNames: ['reeve-wl-matter-data'], removedObjectNames: [] })
        }
        return HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'The adoption did not finish.' },
          { status: 409 },
        )
      }),
    )
    const user = setupUser()
    wrap(true)

    await user.click(await screen.findByTestId(`adopt-choose-${LABEL}`))
    await user.click(screen.getByTestId('adopt-confirm'))

    expect(await screen.findByTestId('adopt-retryable-error')).toHaveTextContent('The adoption did not finish.')
    expect(screen.getByTestId('adopt-confirm')).toBeDisabled()

    await user.click(screen.getByRole('button', { name: /back to candidates/i }))
    await changesFrom(qc)('Workload')
    await waitFor(() =>
      expect(screen.getByTestId(`adopt-candidate-${LABEL}`)).toHaveTextContent('1 resource(s)'),
    )
    await user.click(screen.getByTestId(`adopt-choose-${LABEL}`))
    await user.click(screen.getByTestId('adopt-confirm'))

    expect(await screen.findByTestId('adopt-success')).toHaveTextContent('Removed: nothing')
    expect(evidence[0].expectedImage).toBe('ghcr.io/acme/matter:1.2.3')
    expect(evidence[1].expectedImage).toBeUndefined()
    expect(evidence[1].expectedPvcNames).toEqual(['reeve-wl-matter-data'])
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
