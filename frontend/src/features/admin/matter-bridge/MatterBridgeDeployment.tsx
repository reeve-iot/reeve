import Typography from '@mui/material/Typography'
import { queryKeys } from '../../../lib/queryKeys'
import {
  SingletonApplicationDeploymentCard,
  type SingletonApplication,
} from '../../applications/SingletonApplicationDeployment'
import { MATTER_BRIDGE_APPLICATION_TYPE, MATTER_BRIDGE_WORKLOAD_ID } from './matterBridgeApplication'

const BRIDGE: SingletonApplication = {
  typeId: MATTER_BRIDGE_APPLICATION_TYPE,
  workloadId: MATTER_BRIDGE_WORKLOAD_ID,
  labels: { subject: 'bridge', testId: 'matter-bridge', formTestId: 'bridge' },
  title: 'Matter bridge',
  notDeployed: (
    <>
      <Typography variant="body2" color="textSecondary">
        Reeve runs the bridge through its workload provider. Choose its settings, review what it needs, and deploy it.
        Everything else on these pages works before it runs; nothing is exposed to a controller until it does.
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>
        Run it on a node in the same network segment as the phones and speakers that pair with it: Matter discovery is
        link-local. The IPv6 and mDNS pre-flight and the firewall rules are in <code>docs/operations/matter-bridge.md</code>.
      </Typography>
    </>
  ),
  removeMessage:
    'Its workload is torn down and every controller loses the bridge until it is deployed again with its previous data restored.',
  purgeLabel: 'Also delete its data. The fabrics are lost and every controller has to commission the bridge again.',
  statusKey: queryKeys.matterBridge.status,
}

export function MatterBridgeDeploymentCard() {
  return <SingletonApplicationDeploymentCard app={BRIDGE} />
}
