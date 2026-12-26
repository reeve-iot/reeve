import { useState, type ReactNode } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { PoolReplicasDialog } from './PluginPoolDeployment'

const DELETE_DEFAULT_TEXT =
  'This pool is the default. After it is deleted no pool is the default, and installing a native plugin needs a pool chosen in the install dialog.'
const APPROVE_REQUIRED_TITLE = 'Changing the replica count needs the workloads.approve permission.'

export interface PoolAction {
  label: string
  ariaLabel: string
  disabled: boolean
  title?: string
  destructive?: boolean
  run: () => void
}

export interface PoolActionSet {
  defaultChange: PoolAction
  replicas: PoolAction
  spread: PoolAction | null
  token: PoolAction
  remove: PoolAction
}

function deleteMessage(pool: PluginPoolResponse | null): string {
  const defaultWarning = pool?.isDefault ? ` ${DELETE_DEFAULT_TEXT}` : ''
  return `Delete the pool ${pool?.id ?? ''}? Reeve tears down its workload and its live session ends. This cannot be undone.${defaultWarning}`
}

function spreadResultText(moved: number): string {
  if (moved === 0) return 'No plugin was moved.'
  return moved === 1 ? '1 plugin is moving to another replica.' : `${moved} plugins are moving to other replicas.`
}

export function usePoolActions({ onDeleted }: { onDeleted?: () => void } = {}) {
  const canChange = useIsCapabilityOn('pluginInstall')
  const canApprove = hasPermission('workloads.approve', usePermissions())
  const writeTitle = canChange ? undefined : CAPABILITY_SWITCHED_OFF_TITLE
  const queryClient = useQueryClient()

  const [replicasTarget, setReplicasTarget] = useState<PluginPoolResponse | null>(null)
  const [rotateTarget, setRotateTarget] = useState<PluginPoolResponse | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<PluginPoolResponse | null>(null)
  const [spreadTarget, setSpreadTarget] = useState<PluginPoolResponse | null>(null)
  const [spreadResult, setSpreadResult] = useState<{ poolId: string; moved: number } | null>(null)

  const rotateMutation = useMutation({
    mutationFn: (poolId: string) => apiClient.pluginPools.rotateToken(poolId),
    onSuccess: () => setRotateTarget(null),
    onError: () => undefined,
  })

  const deleteMutation = useMutation({
    mutationFn: (poolId: string) => apiClient.pluginPools.remove(poolId),
    onSuccess: (_result, poolId) => {
      queryClient.setQueryData<PluginPoolResponse[]>(queryKeys.pluginPools, (old) =>
        old?.filter((p) => p.id !== poolId))
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools, refetchType: 'none' })
      void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
      setDeleteTarget(null)
      onDeleted?.()
    },
    onError: () => undefined,
  })

  const spreadMutation = useMutation({
    mutationFn: (poolId: string) => apiClient.pluginPools.spread(poolId),
    onSuccess: ({ moved }, poolId) => {
      setSpreadResult({ poolId, moved })
      setSpreadTarget(null)
    },
    onError: () => undefined,
  })

  const defaultMutation = useMutation({
    mutationFn: (change: { poolId: string; makeDefault: boolean }) =>
      change.makeDefault
        ? apiClient.pluginPools.setDefault(change.poolId)
        : apiClient.pluginPools.clearDefault(change.poolId),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools })
    },
    onError: () => undefined,
  })

  const actionsOf = (pool: PluginPoolResponse): PoolActionSet => ({
    defaultChange: pool.isDefault
      ? {
          label: 'Clear default',
          ariaLabel: `Clear default ${pool.name}`,
          disabled: !canChange || defaultMutation.isPending,
          title: writeTitle,
          run: () => defaultMutation.mutate({ poolId: pool.id, makeDefault: false }),
        }
      : {
          label: 'Make default',
          ariaLabel: `Make ${pool.name} the default`,
          disabled: !canChange || defaultMutation.isPending,
          title: writeTitle,
          run: () => defaultMutation.mutate({ poolId: pool.id, makeDefault: true }),
        },
    replicas: {
      label: 'Replicas',
      ariaLabel: `Change replicas of ${pool.name}`,
      disabled: !canChange || !canApprove || pool.applicationId === null,
      title: writeTitle ?? (canApprove ? undefined : APPROVE_REQUIRED_TITLE),
      run: () => setReplicasTarget(pool),
    },
    spread: (pool.activeReplicas ?? 0) > 1
      ? {
          label: 'Spread plugins evenly',
          ariaLabel: `Spread plugins evenly on ${pool.name}`,
          disabled: !canChange,
          title: writeTitle,
          run: () => { spreadMutation.reset(); setSpreadResult(null); setSpreadTarget(pool) },
        }
      : null,
    token: {
      label: 'New token',
      ariaLabel: `New token for ${pool.name}`,
      disabled: !canChange || pool.applicationId === null,
      title: writeTitle,
      run: () => { rotateMutation.reset(); setRotateTarget(pool) },
    },
    remove: {
      label: 'Delete',
      ariaLabel: `Delete ${pool.name}`,
      disabled: !canChange,
      title: writeTitle,
      destructive: true,
      run: () => { deleteMutation.reset(); setDeleteTarget(pool) },
    },
  })

  const spreadResultOf = (poolId: string): ReactNode =>
    spreadResult?.poolId === poolId ? (
      <Alert severity="success" role="status" sx={{ mt: 2 }} onClose={() => setSpreadResult(null)}>
        {spreadResultText(spreadResult.moved)}
      </Alert>
    ) : null

  const dialogs = (
    <>
      {replicasTarget && <PoolReplicasDialog pool={replicasTarget} onClose={() => setReplicasTarget(null)} />}

      <ConfirmDialog
        open={rotateTarget !== null}
        title="New token"
        message={`A new token ends the live session of the pool ${rotateTarget?.id ?? ''} and the old token stops working. Reeve restarts the pool with the new token.`}
        confirmLabel="Create new token"
        destructive={false}
        busy={rotateMutation.isPending}
        onConfirm={() => { if (rotateTarget) rotateMutation.mutate(rotateTarget.id) }}
        onCancel={() => { rotateMutation.reset(); setRotateTarget(null) }}
      >
        {rotateMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 2 }}>{rotateMutation.error.message}</Alert>
        )}
      </ConfirmDialog>

      <ConfirmDialog
        open={spreadTarget !== null}
        title="Spread plugins evenly"
        message={`Spread the running plugins of the pool ${spreadTarget?.id ?? ''} evenly over its active replicas? Each moved plugin restarts once and its devices do not answer for a moment.`}
        confirmLabel="Spread"
        destructive={false}
        busy={spreadMutation.isPending}
        onConfirm={() => { if (spreadTarget) spreadMutation.mutate(spreadTarget.id) }}
        onCancel={() => { spreadMutation.reset(); setSpreadTarget(null) }}
      >
        {spreadMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 2 }}>{spreadMutation.error.message}</Alert>
        )}
      </ConfirmDialog>

      <ConfirmDialog
        open={deleteTarget !== null}
        title="Delete pool"
        message={deleteMessage(deleteTarget)}
        confirmLabel="Delete"
        busy={deleteMutation.isPending}
        onConfirm={() => { if (deleteTarget) deleteMutation.mutate(deleteTarget.id) }}
        onCancel={() => { deleteMutation.reset(); setDeleteTarget(null) }}
      >
        {deleteMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 2 }}>{deleteMutation.error.message}</Alert>
        )}
      </ConfirmDialog>
    </>
  )

  return {
    actionsOf,
    spreadResultOf,
    defaultError: defaultMutation.isError ? defaultMutation.error : null,
    dialogs,
  }
}
