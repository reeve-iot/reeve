import { cleanup, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { theme } from '../../../lib/theme'
import { apiClient } from '../../../lib/api'
import { useAuthStore } from '../../auth/authStore'
import { formatTimestamp } from '../../../lib/formatDate'
import type { ApplicationPreviewResponse, ApplicationType } from '../../../contracts/generated/applications'
import type {
  MediaPlaneCamerasResponse,
  MediaPlaneHardwareResponse,
  MediaPlaneStatusResponse,
} from '../../../contracts/generated/plugins'
import { MediaPlaneOverviewPage } from './MediaPlaneOverviewPage'
import { MediaPlaneCamerasPage } from './MediaPlaneCamerasPage'
import { MediaPlaneTranscodingPage } from './MediaPlaneTranscodingPage'
import { featureKeys } from '../../../contracts/featureKeys'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: ['cameras.media.view', 'cameras.media.manage', 'integrations.manage', 'workloads.approve'],
    },
    status: 'authenticated',
  })
})

const NOT_DEPLOYED = { planeConfigured: false, remuxConfigured: false, servesIngest: false, missingSettings: [] }

function viewOnly() {
  useAuthStore.setState({
    user: { ...useAuthStore.getState().user!, permissions: ['cameras.media.view'] },
    status: 'authenticated',
  })
}

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{ui}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

const STATUS: MediaPlaneStatusResponse = {
  deployment: { planeConfigured: true, remuxConfigured: true, servesIngest: true, missingSettings: [] },
  controlApiReachable: true,
  remuxReachable: true,
  switches: {
    webRtc: { declared: true, effective: true, disabledReason: null },
    fmp4: { declared: true, effective: true, disabledReason: null },
    transcoding: { declared: true, effective: true, disabledReason: null },
    forceTranscode: { declared: false, effective: false, disabledReason: null },
  },
  aggregates: {
    registeredPaths: 4,
    webRtcSessions: 2,
    rtspReaders: 1,
    transcodedStreams: 1,
    ingestSessionsOnThisReplica: 3,
    ingestCapacityOnThisReplica: 32,
  },
  timeouts: { planeReadTimeoutSeconds: 10, ingestBudgetSeconds: 8, whepWaitSeconds: 12 },
  encoderHardware: null,
  viewerIce: null,
}

const PLANE_TYPE: ApplicationType = {
  typeId: 'media-plane',
  displayName: 'Media plane',
  version: '1.0.0',
  singleton: true,
  deploymentJson: JSON.stringify({
    schemaVersion: 1,
    workloads: [
      {
        id: 'media-plane',
        parameters: [{ name: 'lanHost', displayName: 'LAN host', type: 'text' }],
      },
    ],
  }),
}

const PLANE_PREVIEW: ApplicationPreviewResponse = {
  consent: {
    ok: true,
    error: null,
    repositoryId: '00000000-0000-0000-0000-000000000000',
    version: '1.0.0',
    pluginTypeId: 'media-plane',
    provider: 'docker',
    requiresApprove: true,
    workloads: [],
  },
  requirementsFingerprint: 'fingerprint-1',
  requiresPrivilegedInstall: false,
}

describe('MediaPlaneOverviewPage', () => {
  it('offers to deploy the plane on the overview while it is not deployed', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: {
        planeConfigured: false, remuxConfigured: false, servesIngest: false, missingSettings: [],
      } })
    vi.spyOn(apiClient.applications, 'types').mockResolvedValue([PLANE_TYPE])
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.applications, 'preview').mockResolvedValue(PLANE_PREVIEW)
    wrap(<MediaPlaneOverviewPage />)

    const card = await screen.findByTestId('media-plane-deployment')
    expect(await within(card).findByText('The media plane is not deployed')).toBeInTheDocument()
    expect(await within(card).findByRole('button', { name: 'Review deployment' })).toBeInTheDocument()
    expect(screen.queryByText(/cameras\.mediaPlane/)).not.toBeInTheDocument()
  })

  it('reviews and deploys the media plane type with the fingerprint its review returned', async () => {
    const user = userEvent.setup()
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: NOT_DEPLOYED })
    vi.spyOn(apiClient.applications, 'types').mockResolvedValue([PLANE_TYPE])
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    const preview = vi.spyOn(apiClient.applications, 'preview').mockResolvedValue(PLANE_PREVIEW)
    const deploy = vi.spyOn(apiClient.applications, 'deploy').mockRejectedValue(new Error('stopped here'))
    wrap(<MediaPlaneOverviewPage />)

    await user.type(await screen.findByLabelText(/LAN host/), 'cameras.home.example')
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    await user.click(await screen.findByTestId('media-plane-deploy'))

    await screen.findByTestId('media-plane-deploy-error')
    expect(preview).toHaveBeenCalledWith('media-plane', { parameters: { lanHost: 'cameras.home.example' } })
    expect(deploy).toHaveBeenCalledWith('media-plane', {
      parameters: { lanHost: 'cameras.home.example' },
      requirementsFingerprint: 'fingerprint-1',
    })
  })

  it('tells a viewer who cannot manage integrations that the plane is not deployed, without reading applications', async () => {
    viewOnly()
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: NOT_DEPLOYED })
    const types = vi.spyOn(apiClient.applications, 'types').mockResolvedValue([PLANE_TYPE])
    const list = vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByTestId('media-plane-not-deployed-viewer')).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-deployment')).not.toBeInTheDocument()
    expect(types).not.toHaveBeenCalled()
    expect(list).not.toHaveBeenCalled()
  })

  it('shows a viewer who cannot manage integrations nothing about deploying a plane that runs', async () => {
    viewOnly()
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)

    await screen.findByText(/this replica/i)
    expect(screen.queryByTestId('media-plane-not-deployed-viewer')).not.toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-deployment')).not.toBeInTheDocument()
  })

  it('keeps the deployment card when the plane status cannot be read', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockRejectedValue(new Error('gateway timeout'))
    vi.spyOn(apiClient.applications, 'types').mockResolvedValue([PLANE_TYPE])
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByText('Media plane status is unavailable')).toBeInTheDocument()
    expect(await screen.findByTestId('media-plane-deployment')).toBeInTheDocument()
  })

  it('names the backend setting ingest still lacks as its own code element, never as escaped markup', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      deployment: {
        planeConfigured: true, remuxConfigured: true, servesIngest: false,
        missingSettings: ['Cameras:MediaPlane:IngestAddress'],
      },
    })
    wrap(<MediaPlaneOverviewPage />)

    const notice = await screen.findByTestId('media-plane-ingest-off')
    expect(within(notice).getByText('Cameras:MediaPlane:IngestAddress').tagName).toBe('CODE')
    expect(screen.queryByText(/<\/code>/)).not.toBeInTheDocument()
  })

  it('says nothing about ingest for a plane that is not deployed or one that serves it', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: {
        planeConfigured: false, remuxConfigured: false, servesIngest: false, missingSettings: [],
      } })
    wrap(<MediaPlaneOverviewPage />)
    await screen.findByText(/this replica/i)
    expect(screen.queryByTestId('media-plane-ingest-off')).not.toBeInTheDocument()

    cleanup()
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    await screen.findByText(/this replica/i)
    expect(screen.queryByTestId('media-plane-ingest-off')).not.toBeInTheDocument()
  })

  it('labels the ingest figure as belonging to this replica', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    expect(await screen.findByText(/this replica/i)).toBeInTheDocument()
    expect(screen.getByText('3 / 32')).toBeInTheDocument()
  })

  it('shows the derived timeout ladder', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    expect(await screen.findByText(/10 s/)).toBeInTheDocument()
    expect(screen.getByText(/8 s/)).toBeInTheDocument()
    expect(screen.getByText(/12 s/)).toBeInTheDocument()
  })

  it('hides everything behind the view permission', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    useAuthStore.setState({ user: { ...useAuthStore.getState().user!, permissions: [] }, status: 'authenticated' })
    wrap(<MediaPlaneOverviewPage />)
    expect(await screen.findByText(/settings are restricted/i)).toBeInTheDocument()
  })

  it('reports a failed status read instead of rendering an empty page', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockRejectedValue(new Error('gateway timeout'))
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByText(/status is unavailable/i)).toBeInTheDocument()
    expect(screen.getByText(/gateway timeout/)).toBeInTheDocument()
    expect(screen.queryByText(/the media plane is not deployed/i)).not.toBeInTheDocument()
  })

  it('distinguishes a deployed but unreachable plane from an undeployed one', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      controlApiReachable: false,
      remuxReachable: false,
    })
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByText(/deployed but not answering/i)).toBeInTheDocument()
    expect(screen.queryByText(/the media plane is not deployed/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/cameras\.mediaPlane\.enabled/)).not.toBeInTheDocument()
  })

  it('shows a rung the deployment silenced as still declared', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      deployment: { ...STATUS.deployment, remuxConfigured: false },
      switches: {
        webRtc: { declared: true, effective: true, disabledReason: null },
        fmp4: { declared: true, effective: false, disabledReason: 'The remux is not configured.' },
        transcoding: { declared: false, effective: false, disabledReason: null },
        forceTranscode: { declared: false, effective: false, disabledReason: null },
      },
    })
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByRole('switch', { name: 'fMP4' })).toBeChecked()
    expect(screen.getByRole('switch', { name: 'Transcoding' })).not.toBeChecked()
    expect(screen.getByTestId('media-plane-switch-transcoding')).not.toHaveTextContent(/not configured/)
    expect(screen.getByRole('switch', { name: 'WebRTC' })).toBeEnabled()
  })

  it('disables a switch the deployment did not render, and says why', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      deployment: { ...STATUS.deployment, remuxConfigured: false },
      switches: {
        ...STATUS.switches,
        fmp4: { declared: true, effective: false, disabledReason: 'The remux is not configured.' },
      },
    })
    wrap(<MediaPlaneOverviewPage />)
    const fmp4 = await screen.findByRole('switch', { name: 'fMP4' })
    expect(fmp4).toBeDisabled()
    expect(screen.getByText(/remux is not configured/i)).toBeInTheDocument()
  })

  it('shows the switches to someone who may only view, and will not let them move', async () => {
    useAuthStore.setState({
      user: { ...useAuthStore.getState().user!, permissions: ['cameras.media.view'] },
      status: 'authenticated',
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    expect(await screen.findByRole('switch', { name: 'WebRTC' })).toBeDisabled()
    expect(screen.getByText(/cameras\.media\.manage/)).toBeInTheDocument()
  })

  it('shows managed switches read-only with the managed notice', async () => {
    useAuthStore.setState({
      user: { ...useAuthStore.getState().user!, features: { managedFeatures: [featureKeys.mediaPlane] } },
      status: 'authenticated',
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByRole('switch', { name: 'WebRTC' })).toBeChecked()
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    for (const name of ['WebRTC', 'fMP4', 'Transcoding']) {
      expect(screen.getByRole('switch', { name })).toBeDisabled()
    }
    expect(screen.queryByText(/cameras\.media\.manage/)).not.toBeInTheDocument()
  })

  it('keeps forced re-encoding read-only on the transcoding page while the switches are managed', async () => {
    useAuthStore.setState({
      user: { ...useAuthStore.getState().user!, features: { managedFeatures: [featureKeys.mediaPlane] } },
      status: 'authenticated',
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByRole('switch', { name: 'Force re-encoding' })).toBeDisabled()
    expect(screen.getByRole('switch', { name: 'Transcoding' })).toBeDisabled()
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
  })

  it('sends every switch on a change', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    const save = vi.spyOn(apiClient.mediaPlane, 'updateSwitches').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    await userEvent.click(await screen.findByRole('switch', { name: 'WebRTC' }))
    expect(save).toHaveBeenCalledWith({
      webRtcEnabled: false,
      fmp4Enabled: true,
      transcodingEnabled: true,
      forceTranscodeEnabled: false,
    })
  })

  it('re-reads the status after a save', async () => {
    const status = vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.mediaPlane, 'updateSwitches').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)
    await screen.findByRole('switch', { name: 'WebRTC' })
    status.mockClear()

    await userEvent.click(screen.getByRole('switch', { name: 'WebRTC' }))
    await vi.waitFor(() => expect(status).toHaveBeenCalled())
  })

  it('reports a failed save and leaves the switch where it was', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.mediaPlane, 'updateSwitches').mockRejectedValue(new Error('gateway timeout'))
    wrap(<MediaPlaneOverviewPage />)

    await userEvent.click(await screen.findByRole('switch', { name: 'WebRTC' }))
    expect(await screen.findByTestId('media-plane-switch-error')).toHaveTextContent(/gateway timeout/)
    expect(screen.getByRole('switch', { name: 'WebRTC' })).toBeChecked()
  })

  it('says what a switched-off transport actually leaves behind', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)

    expect(await screen.findByText(/stops it being offered to new viewers/i)).toBeInTheDocument()
    expect(screen.getByText(/runs to the end of their session/i)).toBeInTheDocument()
    expect(screen.getByText(/nothing is unregistered/i)).toBeInTheDocument()
    expect(screen.queryByText(/sweep/i)).not.toBeInTheDocument()
  })

  it('says the cameras are freed, and that a viewer already watching keeps their stream', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneOverviewPage />)

    const caption = await screen.findByText(/stops it being offered to new viewers/i)
    expect(caption).toHaveTextContent(/lets go of the cameras it was dialling/i)
    expect(caption).toHaveTextContent(/within about a minute of them stopping/i)
    expect(caption).toHaveTextContent(/only ever released while nothing is reading it/i)
  })
})

const CAMERAS: MediaPlaneCamerasResponse = {
  cameras: [
    {
      path: 'reeve-aaa',
      deviceId: '00000000-0000-4000-8000-000000000001',
      deviceName: 'Front door',
      publishedVideoCodec: 'H264',
      ready: true,
      readySinceUtc: '2026-09-08T10:00:00Z',
      readers: 2,
      bytesReceived: 1024,
      bytesSent: 2048,
      transcoded: false,
      transcodeHardware: null,
    },
  ],
  orphanPaths: ['reeve-orphaned'],
}

describe('MediaPlaneCamerasPage', () => {
  it('names the camera rather than the hashed path', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue(CAMERAS)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)
    expect(await screen.findByText('Front door')).toBeInTheDocument()
    expect(screen.getByText('H264')).toBeInTheDocument()
  })

  it('lists paths no camera claims separately', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue(CAMERAS)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)
    expect(await screen.findByText(/reeve-orphaned/)).toBeInTheDocument()
    expect(screen.getByText(/no camera claims/i)).toBeInTheDocument()
  })

  it('promises the sweep only for the paths the sweep can actually delete', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({
      ...CAMERAS,
      orphanPaths: ['reeve-orphaned', 'all_others'],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    const ours = await screen.findByTestId('media-plane-orphan-reeve-orphaned')
    const theirs = screen.getByTestId('media-plane-orphan-all_others')
    expect(ours).toHaveTextContent(/a sweep drops it within minutes/i)
    expect(theirs).toHaveTextContent(/the sweep never removes it/i)
    expect(theirs).not.toHaveTextContent(/sweep drops it/i)
  })

  it('reads the byte counters and the transcoding verdict off each row', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({
      ...CAMERAS,
      cameras: [{ ...CAMERAS.cameras[0], transcoded: true, transcodeHardware: 'vaapi' }],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    const row = await screen.findByTestId('media-plane-camera-reeve-aaa')
    expect(row).toHaveTextContent('1.0 KiB / 2.0 KiB')
    expect(row).toHaveTextContent('vaapi')
  })

  it('names a transcode with no accelerator as software rather than as none', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({
      ...CAMERAS,
      cameras: [{ ...CAMERAS.cameras[0], transcoded: true, transcodeHardware: null }],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    expect(await screen.findByText('Software')).toBeInTheDocument()
  })

  it('says nothing is publishing rather than showing an empty table', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    expect(await screen.findByText(/no camera is publishing/i)).toBeInTheDocument()
    expect(screen.queryByText(/no camera claims/i)).not.toBeInTheDocument()
  })

  it('points to the overview instead of the empty state when the plane is not deployed', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: {
        planeConfigured: false, remuxConfigured: false, servesIngest: false, missingSettings: [],
      } })
    wrap(<MediaPlaneCamerasPage />)

    const notice = await screen.findByTestId('media-plane-not-deployed')
    expect(within(notice).getByRole('link', { name: 'Overview' })).toHaveAttribute('href', '/app/admin/media-plane')
    expect(screen.queryByText(/no camera is publishing/i)).not.toBeInTheDocument()
  })

  it('keeps the ordinary empty state for a deployed plane with nothing publishing', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    expect(await screen.findByText(/no camera is publishing/i)).toBeInTheDocument()
    expect(screen.queryByText(/the media plane is not deployed/i)).not.toBeInTheDocument()
  })

  it('reads an unreachable control API as an outage rather than as a quiet plane', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, controlApiReachable: false })
    wrap(<MediaPlaneCamerasPage />)

    const alert = await screen.findByTestId('media-plane-control-api-unreachable')
    expect(alert).toHaveTextContent(/deployed but did not answer/i)
    expect(alert).not.toHaveTextContent('Cameras:MediaPlane')
    expect(screen.queryByText(/no camera is publishing/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/the media plane is not deployed/i)).not.toBeInTheDocument()
  })

  it('names the switches when both live rungs are off rather than reporting a quiet plane', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      switches: {
        webRtc: { declared: false, effective: false, disabledReason: null },
        fmp4: { declared: false, effective: false, disabledReason: null },
        transcoding: { declared: true, effective: true, disabledReason: null },
        forceTranscode: { declared: false, effective: false, disabledReason: null },
      },
    })
    wrap(<MediaPlaneCamerasPage />)

    const notice = await screen.findByTestId('media-plane-rungs-switched-off')
    expect(notice).toHaveTextContent(/both live rungs are switched off/i)
    expect(notice).toHaveTextContent(/Media plane → Overview/)
    expect(screen.queryByText(/no camera is publishing/i)).not.toBeInTheDocument()
  })

  it('reports the outage ahead of the switches when both are true', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockResolvedValue({ cameras: [], orphanPaths: [] })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      controlApiReachable: false,
      switches: {
        webRtc: { declared: false, effective: false, disabledReason: null },
        fmp4: { declared: false, effective: false, disabledReason: null },
        transcoding: { declared: true, effective: true, disabledReason: null },
        forceTranscode: { declared: false, effective: false, disabledReason: null },
      },
    })
    wrap(<MediaPlaneCamerasPage />)

    expect(await screen.findByTestId('media-plane-control-api-unreachable')).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-rungs-switched-off')).not.toBeInTheDocument()
  })

  it('reports a failed camera read instead of rendering an empty page', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getCameras').mockRejectedValue(new Error('gateway timeout'))
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneCamerasPage />)

    expect(await screen.findByText(/camera list is unavailable/i)).toBeInTheDocument()
    expect(screen.getByText(/gateway timeout/)).toBeInTheDocument()
  })
})

const HARDWARE: MediaPlaneHardwareResponse = {
  configuredEncoderHardware: 'vaapi',
  remuxReachable: true,
  probedAtUtc: '2026-09-08T10:00:00Z',
  entries: [
    { codec: 'h264', requestedAccelerator: 'vaapi', available: false, reportedName: null },
    { codec: 'h265', requestedAccelerator: 'cuda', available: true, reportedName: 'CUDA' },
  ],
}

describe('MediaPlaneTranscodingPage', () => {
  it('contrasts the configured accelerator with what the probe found', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)
    expect(await screen.findByText(/configured for vaapi/i)).toBeInTheDocument()
    expect(screen.getByText(/not reachable/i)).toBeInTheDocument()
  })

  it('re-probes only when asked', async () => {
    const probe = vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)
    await screen.findByText(/configured for vaapi/i)
    probe.mockClear()
    await userEvent.click(screen.getByRole('button', { name: /probe again/i }))
    expect(probe).toHaveBeenCalledWith(true, expect.anything())
  })

  it('never re-probes on a timer', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const probe = vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
      vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
      wrap(<MediaPlaneTranscodingPage />)
      await screen.findByText(/configured for vaapi/i)

      await vi.advanceTimersByTimeAsync(120_000)
      expect(probe).toHaveBeenCalledTimes(1)
    } finally {
      vi.useRealTimers()
    }
  })

  it('dates the held reading', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    const probedAt = await screen.findByTestId('media-plane-probed-at')
    expect(probedAt).toHaveTextContent(formatTimestamp(HARDWARE.probedAtUtc))
    expect(probedAt).not.toHaveTextContent(formatTimestamp(null))
  })

  it('names the plane parameters that would fix an unreachable accelerator', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    const alert = await screen.findByTestId('media-plane-accelerator-missing')
    expect(within(alert).getByText('gpu').tagName).toBe('CODE')
    expect(within(alert).getByText('gpuResource').tagName).toBe('CODE')
    expect(alert).not.toHaveTextContent('cameras.mediaPlane')
  })

  it('stays quiet when the configured accelerator is one the probe reached', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue({
      ...HARDWARE,
      entries: [{ codec: 'h264', requestedAccelerator: 'VAAPI', available: true, reportedName: 'VAAPI' }],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByText(/configured for vaapi/i)).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-accelerator-missing')).not.toBeInTheDocument()
  })

  it('separates a silent remux from one reporting no accelerator', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue({
      configuredEncoderHardware: 'vaapi',
      remuxReachable: false,
      probedAtUtc: '2026-09-08T10:00:00Z',
      entries: [],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByTestId('media-plane-probe-unreachable')).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-accelerator-missing')).not.toBeInTheDocument()
  })

  it('says software rather than nothing when no accelerator is deployed', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue({
      ...HARDWARE,
      configuredEncoderHardware: null,
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByText(/no accelerator configured/i)).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-accelerator-missing')).not.toBeInTheDocument()
  })

  it('shows the deployment answer instead of describing a remux that was never deployed', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue({
      configuredEncoderHardware: null,
      remuxReachable: false,
      probedAtUtc: '2026-09-08T10:00:00Z',
      entries: [],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({ ...STATUS, deployment: {
        planeConfigured: false, remuxConfigured: false, servesIngest: false, missingSettings: [],
      } })
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByTestId('media-plane-not-deployed')).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-probe-unreachable')).not.toBeInTheDocument()
    expect(screen.queryByText(/no accelerator configured/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-probed-at')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /probe again/i })).not.toBeInTheDocument()
  })

  it('dates no probe on a remux that has answered none', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue({
      ...HARDWARE,
      remuxReachable: false,
      entries: [],
    })
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    const probedAt = await screen.findByTestId('media-plane-probed-at')
    expect(probedAt).toHaveTextContent(/no reading is held/i)
    expect(probedAt).not.toHaveTextContent(formatTimestamp(HARDWARE.probedAtUtc))
    expect(screen.getByRole('button', { name: /probe again/i })).toBeEnabled()
  })

  it('counts the transcoded streams beside the switch that governs them', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    expect(await screen.findByTestId('media-plane-transcoded-streams')).toHaveTextContent('1')
    expect(screen.getByRole('switch', { name: 'Transcoding' })).toBeChecked()
    expect(screen.getByText(/costs almost nothing/i)).toBeInTheDocument()
  })

  it('saves the whole set from this tab too', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      switches: {
        webRtc: { declared: false, effective: false, disabledReason: null },
        fmp4: { declared: true, effective: true, disabledReason: null },
        transcoding: { declared: true, effective: true, disabledReason: null },
        forceTranscode: { declared: false, effective: false, disabledReason: null },
      },
    })
    const save = vi.spyOn(apiClient.mediaPlane, 'updateSwitches').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    await userEvent.click(await screen.findByRole('switch', { name: 'Transcoding' }))
    expect(save).toHaveBeenCalledWith({
      webRtcEnabled: false, fmp4Enabled: true, transcodingEnabled: false, forceTranscodeEnabled: false,
    })
  })

  it('offers forcing beside transcoding, and sends it without disturbing the rest', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    const save = vi.spyOn(apiClient.mediaPlane, 'updateSwitches').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    await userEvent.click(await screen.findByRole('switch', { name: 'Force re-encoding' }))
    expect(save).toHaveBeenCalledWith({
      webRtcEnabled: true, fmp4Enabled: true, transcodingEnabled: true, forceTranscodeEnabled: true,
    })
  })

  it('says what forcing costs before it is moved', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MediaPlaneTranscodingPage />)

    const control = await screen.findByTestId('media-plane-switch-force-transcode')
    expect(control).toHaveTextContent(/one encode per camera/i)
  })

  it('names re-encoding, not the remux, when forcing is asked for with transcoding off', async () => {
    vi.spyOn(apiClient.mediaPlane, 'getHardware').mockResolvedValue(HARDWARE)
    vi.spyOn(apiClient.mediaPlane, 'getStatus').mockResolvedValue({
      ...STATUS,
      switches: {
        webRtc: { declared: true, effective: true, disabledReason: null },
        fmp4: { declared: true, effective: true, disabledReason: null },
        transcoding: { declared: false, effective: false, disabledReason: null },
        forceTranscode: {
          declared: true,
          effective: false,
          disabledReason: 'Re-encoding is switched off.',
        },
      },
    })
    wrap(<MediaPlaneTranscodingPage />)

    const control = await screen.findByTestId('media-plane-switch-force-transcode')
    expect(control).toHaveTextContent('Re-encoding is switched off.')
  })
})
