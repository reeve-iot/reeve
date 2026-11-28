import { useEffect } from 'react'
import { useSearchParams } from 'react-router-dom'
import Box from '@mui/material/Box'
import Alert from '@mui/material/Alert'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import { PageHeader } from '../../../components/PageHeader'
import { usePermissions } from '../../auth/authStore'
import { StoredSecretsPage } from './StoredSecretsPage'
import { SecretProvidersPage } from './SecretProvidersPage'

export function SecretsPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('secrets.bind')
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') === 'stored' ? 'stored' : 'providers'

  useEffect(() => {
    if (params.get('tab') !== tab) setParams({ tab }, { replace: true })
  }, [params, setParams, tab])

  if (!canManage) return <Box sx={{ p: 3 }}><Alert severity="warning" role="alert">
    <strong>Secrets are restricted.</strong> The current role does not include `secrets.bind` permission.
  </Alert></Box>
  return <Box sx={{ width: '100%', maxWidth: 1100, mx: 'auto' }}>
    <Box sx={{ px: 3, pt: 3, pb: 1 }}>
      <PageHeader title="Secrets" subtitle="Secret providers and where stored values live." />
    </Box>
    <Tabs value={tab} onChange={(_, value: string) => setParams({ tab: value })} aria-label="Secrets sections" variant="fullWidth">
      <Tab value="providers" label="Secret providers" />
      <Tab value="stored" label="Stored secrets" />
    </Tabs>
    {tab === 'stored' ? <StoredSecretsPage /> : <SecretProvidersPage />}
  </Box>
}
