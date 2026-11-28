import { Link as RouterLink } from 'react-router-dom'
import { Chip, Link, Stack, Typography } from '@mui/material'
import type { z } from 'zod'
import { systemCertificatesDetailSchema, systemKeyRingSchema, systemSecretsDetailSchema } from '../../contracts/generated/ops'
import type { Alert } from '../../contracts/alertContracts'
import { alertsOfProvider, alertsOfUnresolvedReferences, firstComeMarks, isProviderHealthy } from './alertClaims'
import { NativeAlertMarks } from './NativeAlertMarks'
import { Timestamp } from '../../lib/Timestamp'

type SecretsDetail = z.infer<typeof systemSecretsDetailSchema>
type KeyRing = z.infer<typeof systemKeyRingSchema>
type Certificates = z.infer<typeof systemCertificatesDetailSchema>

const LIST_SX = { listStyle: 'none', m: 0, p: 0 } as const
const ITEM_SX = { alignItems: 'baseline', flexWrap: 'wrap', columnGap: 1, rowGap: 0.25 } as const

export function SecretsBody({ detail, alerts = [] }: { detail: SecretsDetail; alerts?: readonly Alert[] }) {
  const fresh = firstComeMarks()
  return (
    <Stack spacing={1.5}>
      {detail.providers.length > 0 ? (
        <Stack component="ul" spacing={0.75} sx={LIST_SX} aria-label="Secret providers">
          {detail.providers.map((provider) => {
            const healthy = isProviderHealthy(provider.status)
            return (
              <Stack key={`${provider.replicaId}-${provider.providerId}`} component="li" direction="row" sx={ITEM_SX}>
                <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{provider.providerId}</Typography>
                <Chip size="small" color={healthy ? 'default' : 'error'} variant="outlined" label={provider.status} />
                <Typography variant="body2" color="textSecondary">on {provider.replicaId}</Typography>
                {provider.reason ? <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{provider.reason}</Typography> : null}
                {healthy ? null : <NativeAlertMarks alerts={fresh(alertsOfProvider(alerts, provider.providerId))} boxId="secrets" />}
              </Stack>
            )
          })}
        </Stack>
      ) : null}
      <Typography variant="body2" component="div" data-testid="unresolved-references">
        {detail.unresolvedSecretReferences === 0
          ? 'Every secret reference resolves.'
          : `${detail.unresolvedSecretReferences} secret ${detail.unresolvedSecretReferences === 1 ? 'reference does' : 'references do'} not resolve.`}
        {detail.unresolvedSecretReferencesScannedAtUtc ? <> Checked <Timestamp value={detail.unresolvedSecretReferencesScannedAtUtc} />.</> : ''}{' '}
        <Link component={RouterLink} to={detail.unresolvedSecretReferences > 0 ? '/app/admin/integrations/secrets?tab=stored' : '/app/admin/integrations/secrets'}>
          Manage secrets
        </Link>
        {detail.unresolvedSecretReferences > 0 ? <NativeAlertMarks alerts={fresh(alertsOfUnresolvedReferences(alerts))} boxId="secrets" /> : null}
      </Typography>
    </Stack>
  )
}

export function KeyRingBody({ keyRing }: { keyRing: KeyRing }) {
  const rows: Array<[string, string]> = [
    ['Posture', keyRing.posture === 'Wrapped' ? 'Wrapped by a key-encryption key' : 'Built in'],
    ['Active key-encryption key', keyRing.activeKekVersion ?? 'none'],
    ['Oldest key-encryption key', keyRing.oldestKekVersion ?? 'none'],
    ['Keys', `${keyRing.keyCount} (${keyRing.wrappedKeyCount} wrapped)`],
  ]
  return (
    <Stack spacing={1}>
      <Stack component="dl" spacing={0.5} sx={{ m: 0 }}>
        {rows.map(([term, value]) => (
          <Stack key={term} direction="row" sx={ITEM_SX}>
            <Typography component="dt" variant="body2" color="textSecondary">{term}</Typography>
            <Typography component="dd" variant="body2" sx={{ m: 0, overflowWrap: 'anywhere' }}>{value}</Typography>
          </Stack>
        ))}
      </Stack>
      {keyRing.keysUsingOlderKek > 0 ? (
        <Typography variant="body2" color="textSecondary">
          {keyRing.keysUsingOlderKek === 1 ? '1 key is' : `${keyRing.keysUsingOlderKek} keys are`} still wrapped by an older key-encryption key.
        </Typography>
      ) : null}
    </Stack>
  )
}

function sourceLabel(source: string): string {
  if (source === 'Tls:TrustedCaCertificates') return 'Workload trusted CAs'
  const provider = /^SecretProviders__(.+)__Parameters__CaBundle$/.exec(source)
  return provider ? `CA bundle of provider ${provider[1]}` : source
}

export function CertificatesBody({ detail }: { detail: Certificates }) {
  const certificates = [...detail.certificates].sort((a, b) => a.notAfterUtc.localeCompare(b.notAfterUtc))
  return (
    <Stack component="ul" spacing={1.25} sx={LIST_SX} aria-label="Certificates">
      {certificates.map((certificate) => (
        <Stack key={`${certificate.source}-${certificate.thumbprint}`} component="li" spacing={0.25}>
          <Stack direction="row" sx={ITEM_SX}>
            <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{certificate.subject}</Typography>
            {certificate.expired ? <Chip size="small" color="error" variant="outlined" label="Expired" />
              : !certificate.valid ? <Chip size="small" color="warning" variant="outlined" label="Not valid yet" />
              : certificate.expiresWithin30Days ? <Chip size="small" color="warning" variant="outlined" label="Expires within 30 days" /> : null}
          </Stack>
          <Typography variant="caption" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
            {sourceLabel(certificate.source)} · issued by {certificate.issuer}
          </Typography>
          <Typography variant="caption" color="textSecondary">
            Valid <Timestamp value={certificate.notBeforeUtc} variant="absolute" fallback="Not reported" /> to <Timestamp value={certificate.notAfterUtc} variant="absolute" fallback="Not reported" />
          </Typography>
        </Stack>
      ))}
    </Stack>
  )
}
