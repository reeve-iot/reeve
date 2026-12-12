import { Link as RouterLink } from 'react-router-dom'
import { Link, Typography } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { systemCertificatesDetailSchema, systemKeyRingSchema, systemSecretsDetailSchema } from '../../contracts/generated/ops'
import { unclaimedBySecrets } from './alertClaims'
import { detailOf } from './detailOf'
import { BoxesSkeleton, BoxStack, SystemTab, type BoxEntry } from './BoxStack'
import { isProblemBox } from './boxCatalog'
import { CertificatesBody, KeyRingBody, SecretsBody } from './SecurityBodies'
import { useBoxAlerts } from './useBoxAlerts'
import { useSystemStatus } from './useSystemStatus'

const BOX_IDS = ['secrets', 'security', 'certificates', 'egress'] as const

function entryOf(id: (typeof BOX_IDS)[number], box: SystemStatusBox, secretAlerts: readonly Alert[] | undefined): BoxEntry {
  const entry: BoxEntry = { box }
  if (id === 'secrets') {
    const detail = detailOf(box, systemSecretsDetailSchema)
    if (detail) entry.body = <SecretsBody detail={detail} alerts={secretAlerts} />
    entry.alerts = { skip: (alert) => unclaimedBySecrets([alert], detail).length === 0 }
  } else if (id === 'security') {
    const keyRing = detailOf(box, systemKeyRingSchema)
    if (keyRing) entry.body = <KeyRingBody keyRing={keyRing} />
  } else if (id === 'certificates') {
    const detail = detailOf(box, systemCertificatesDetailSchema)
    if (detail && detail.certificates.length > 0) entry.body = <CertificatesBody detail={detail} />
  } else if (box.state === 'Attention') {
    entry.body = <Typography variant="body2"><Link component={RouterLink} to="/app/admin/egress">Open the egress page</Link></Typography>
  }
  return entry
}

function Content() {
  const status = useSystemStatus()
  const secrets = status.data?.boxes.find((item) => item.id === 'secrets')
  const secretAlerts = useBoxAlerts('secrets', !!secrets && isProblemBox(secrets)).data?.items
  if (!status.data) return status.error ? null : <BoxesSkeleton />
  const entries: BoxEntry[] = []
  for (const id of BOX_IDS) {
    const box = status.data.boxes.find((item) => item.id === id)
    if (!box) continue
    const entry = entryOf(id, box, secretAlerts)
    entries.push(entry)
  }
  return <BoxStack entries={entries} />
}

export function SecurityTab() {
  return <SystemTab tabId="security"><Content /></SystemTab>
}
