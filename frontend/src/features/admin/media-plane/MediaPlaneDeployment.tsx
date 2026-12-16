import Typography from '@mui/material/Typography'
import { queryKeys } from '../../../lib/queryKeys'
import {
  SingletonApplicationDeploymentCard,
  type SingletonApplication,
} from '../../applications/SingletonApplicationDeployment'

export const MEDIA_PLANE_APPLICATION_TYPE = 'media-plane'
export const MEDIA_PLANE_WORKLOAD_ID = 'media-plane'

const PLANE: SingletonApplication = {
  typeId: MEDIA_PLANE_APPLICATION_TYPE,
  workloadId: MEDIA_PLANE_WORKLOAD_ID,
  labels: { subject: 'media plane', testId: 'media-plane', formTestId: 'media-plane' },
  title: 'media plane',
  notDeployed: (
    <>
      <Typography variant="body2" color="textSecondary">
        Reeve runs the media plane, MediaMTX and the go2rtc remux in one container, through its workload provider.
        Choose its settings, review what it needs, and deploy it. Until it runs, viewers reach each camera through its
        plugin.
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>
        Viewers outside the cluster reach it on port 8189, UDP and TCP: publish that port with{' '}
        <code>network.externalService</code> (<code>host</code> on Docker, <code>loadBalancer</code> or{' '}
        <code>nodePort</code> on Kubernetes) and name the address viewers use in <code>lanHost</code> or{' '}
        <code>publicHost</code>. The details are in <code>docs/operations/media-plane.md</code>.
      </Typography>
    </>
  ),
  removeMessage: 'Its workload is torn down and every viewer falls back to the camera plugins until it is deployed again.',
  purgeLabel: 'Also forget its password and ingest secret. A new deployment gets new ones.',
  statusKey: queryKeys.mediaPlane.status,
}

export function MediaPlaneDeploymentCard() {
  return <SingletonApplicationDeploymentCard app={PLANE} />
}
