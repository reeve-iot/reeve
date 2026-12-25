import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { DemoContentPreflightResponse } from '../../contracts/generated/ops'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { DeployPoolDialog } from '../admin/PluginPoolDeployment'
import { usePluginPoolApplications } from '../admin/pluginPoolApplications'

const FIRST_POOL = { id: 'main', name: 'Main' }

interface PoolBlockerNoticeProps {
  preflight: DemoContentPreflightResponse
  disabled: boolean
  onOpenPools: () => void
}

export function PoolBlockerNotice({ preflight, disabled, onOpenPools }: PoolBlockerNoticeProps) {
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const mayDeploy =
    preflight.blocker === 'noPluginPool'
    && pluginInstallOn
    && hasPermission('integrations.manage', permissions)
    && hasPermission('workloads.approve', permissions)
  const { type } = usePluginPoolApplications(mayDeploy)
  const [deploying, setDeploying] = useState(false)

  const defaultMutation = useMutation({
    mutationFn: (pool: PluginPoolResponse) => apiClient.pluginPools.setDefault(pool.id),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools })
      void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
      void queryClient.invalidateQueries({ queryKey: queryKeys.onboarding.demoPreflight })
    },
  })

  const deployable = mayDeploy && type !== null

  if (preflight.blocker === 'pluginListLoading') {
    return (
      <Alert severity="info" icon={<CircularProgress size={20} />} data-testid="demo-preflight-loading">
        {preflight.reason} This takes a minute or two. Demo content can be chosen as soon as it is done.
      </Alert>
    )
  }

  return (
    <>
      <Alert
        severity="info"
        data-testid="demo-preflight-pool"
        action={
          deployable ? (
            <Button color="inherit" size="small" onClick={() => setDeploying(true)} disabled={disabled || defaultMutation.isPending}>
              Deploy a pool
            </Button>
          ) : (
            <Button color="inherit" size="small" onClick={onOpenPools} disabled={disabled}>
              Open plugin pools
            </Button>
          )
        }
      >
        {preflight.reason}{' '}
        {deployable
          ? 'Deploy one here. Demo content can be chosen as soon as the pool runs.'
          : `${preflight.blocker === 'pluginPoolNotReady' ? 'A pool that was just deployed needs a minute to start, and this page follows it. ' : ''}Opening the plugin pools finishes setup without demo content; you can add it later from System → Home settings.`}
      </Alert>
      {defaultMutation.error ? (
        <Alert severity="error" role="alert">
          The pool was deployed, but it could not be made the default: {defaultMutation.error.message}
        </Alert>
      ) : null}
      <DeployPoolDialog
        open={deploying}
        type={type}
        suggested={FIRST_POOL}
        onClose={() => setDeploying(false)}
        onDeployed={(pool) => {
          setDeploying(false)
          defaultMutation.mutate(pool)
        }}
      />
    </>
  )
}
