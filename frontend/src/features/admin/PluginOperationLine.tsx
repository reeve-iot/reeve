import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Link from '@mui/material/Link'
import type { SxProps, Theme } from '@mui/material/styles'
import type { PluginOperation } from '../../contracts/generated/plugins'
import { isPluginOperationOpen } from './usePluginOperations'

function actionText({ kind, toVersion }: PluginOperation): string {
  if (kind === 'Uninstall') return 'Uninstalling'
  return toVersion ? `Installing ${toVersion}` : 'Installing'
}

function progressText(operation: PluginOperation): string {
  if (operation.phase === 'CheckingInPool') return 'The pool checks the build'
  if (operation.phase === 'UpdatingContainers') return 'Updating the containers'
  return actionText(operation)
}

interface PluginOperationLineProps {
  operation: PluginOperation | undefined
  instanceId: string | null
  sx?: SxProps<Theme>
}

export function PluginOperationLine({ operation, instanceId, sx }: PluginOperationLineProps) {
  if (operation?.phase === 'Failed') {
    return (
      <Alert severity="error" role="status" sx={sx} data-testid="plugin-operation-failed">
        {actionText(operation)} failed{operation.reason ? `: ${operation.reason}` : '.'}
      </Alert>
    )
  }
  if (!operation || !isPluginOperationOpen(operation)) return null
  return (
    <Alert severity="info" role="status" sx={sx} data-testid="plugin-operation-running">
      {progressText(operation)}
      {operation.phase === 'UpdatingContainers' && instanceId ? (
        <>
          {'. '}
          <Link component={RouterLink} to={`/app/admin/plugins/${instanceId}/deployment`}>View the update</Link>
        </>
      ) : null}
    </Alert>
  )
}
