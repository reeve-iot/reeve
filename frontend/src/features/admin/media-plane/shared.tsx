import { Fragment, useEffect, useRef } from 'react'
import type { ReactNode } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { MEDIA_PLANE_TABS } from '../../layout/pageTabsConfig'
import { useAuthStore, useIsFeatureManaged } from '../../auth/authStore'
import { ManagedFeatureNotice } from '../../../components/ManagedFeatureNotice'
import { ManagedSection, ManagedSwitch } from '../../../components/ManagedSection'
import { featureKeys } from '../../../contracts/featureKeys'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { servedBy, toSwitchesRequest } from './format'
import type { MediaPlaneSwitchName } from './format'
import type { MediaPlaneStatusResponse, UpdateMediaPlaneSwitchesRequest } from '../../../contracts/generated/plugins'

const EMPTY_PERMISSIONS: readonly string[] = []

export function MediaPlaneShell({
  title,
  subtitle,
  children,
}: {
  title: string
  subtitle: string
  children: ReactNode
}) {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const canView = permissions.includes('cameras.media.view')

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Media plane settings are restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include the cameras.media.view permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <Box>
        <PageTabs tabs={MEDIA_PLANE_TABS} ariaLabel="Media plane sections" />
      </Box>
      <PageHeader title={title} subtitle={subtitle} />
      {children}
    </Stack>
  )
}

const SWITCH_LABELS: Record<MediaPlaneSwitchName, string> = {
  webRtc: 'WebRTC',
  fmp4: 'fMP4',
  transcoding: 'Transcoding',
  forceTranscode: 'Force re-encoding',
}

const SWITCH_HINTS: Partial<Record<MediaPlaneSwitchName, string>> = {
  forceTranscode:
    'Re-encodes every camera, including the ones a viewer could already play. For testing the encoder; it costs one encode per camera.',
}

const SWITCH_TEST_IDS: Record<MediaPlaneSwitchName, string> = {
  webRtc: 'media-plane-switch-webrtc',
  fmp4: 'media-plane-switch-fmp4',
  transcoding: 'media-plane-switch-transcoding',
  forceTranscode: 'media-plane-switch-force-transcode',
}

export function MediaPlaneSwitchControls({
  status,
  names,
}: {
  status: MediaPlaneStatusResponse
  names: readonly MediaPlaneSwitchName[]
}) {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const managed = useIsFeatureManaged(featureKeys.mediaPlane)
  const canManage = permissions.includes('cameras.media.manage')
  const queryClient = useQueryClient()

  const wasManaged = useRef(managed)
  useEffect(() => {
    if (managed && !wasManaged.current) void queryClient.invalidateQueries({ queryKey: queryKeys.mediaPlane.status })
    wasManaged.current = managed
  }, [managed, queryClient])

  const save = useMutation({
    mutationFn: (payload: UpdateMediaPlaneSwitchesRequest) => apiClient.mediaPlane.updateSwitches(payload),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: queryKeys.mediaPlane.status }),
  })

  return (
    <Box>
      {managed && <ManagedFeatureNotice sx={{ mb: 2 }} />}
      <ManagedSection managed={managed}>
        <Stack direction="row" spacing={4} sx={{ flexWrap: 'wrap', alignItems: 'flex-start' }}>
          {names.map((name) => (
            <Box key={name} data-testid={SWITCH_TEST_IDS[name]}>
              <FormControlLabel
                label={SWITCH_LABELS[name]}
                control={
                  <ManagedSwitch
                    size="small"
                    checked={status.switches[name].declared}
                    disabled={!canManage || !servedBy(name, status.deployment) || save.isPending}
                    onChange={(event) =>
                      save.mutate(toSwitchesRequest(status.switches, name, event.target.checked))
                    }
                  />
                }
              />
              {status.switches[name].disabledReason && (
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                  {status.switches[name].disabledReason}
                </Typography>
              )}
              {SWITCH_HINTS[name] && (
                <Typography
                  variant="caption"
                  color="textSecondary"
                  sx={{ display: 'block', maxWidth: 320 }}
                >
                  {SWITCH_HINTS[name]}
                </Typography>
              )}
            </Box>
          ))}
        </Stack>
      </ManagedSection>
      {!managed && !canManage && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
          Moving these takes the cameras.media.manage permission, which this role does not have.
        </Typography>
      )}
      {!managed && save.error && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }} data-testid="media-plane-switch-error">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>The switch was not saved</Typography>
          <Typography variant="body2" color="textSecondary">
            {save.error.message} — nothing changed for any viewer.
          </Typography>
        </Alert>
      )}
    </Box>
  )
}

export function NotDeployedNotice({
  component,
  helmValue,
  composeHint,
  missingSettings,
}: {
  component: string
  helmValue: string
  composeHint: ReactNode
  missingSettings: string[]
}) {
  return (
    <Alert severity="info" role="status">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        {component} is not deployed in this installation
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
        <strong>Kubernetes (Helm):</strong> set <code>{helmValue}</code> and upgrade the release.{' '}
        <strong>Docker Compose:</strong> {composeHint}
      </Typography>
      {missingSettings.length > 0 && (
        <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>
          Configured partially — still missing:{' '}
          {missingSettings.map((setting, index) => (
            <Fragment key={setting}>
              {index > 0 && <span>, </span>}
              <code>{setting}</code>
            </Fragment>
          ))}
          . A half-configured plane is treated as off rather than as an error, so nothing here is reached.
        </Typography>
      )}
    </Alert>
  )
}
