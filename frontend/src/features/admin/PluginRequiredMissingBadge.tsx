import { useQuery } from '@tanstack/react-query'
import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export function PluginRequiredMissingBadge({ pluginTypeId }: { pluginTypeId: string }) {
  const query = useQuery({
    queryKey: queryKeys.pluginPermissions(pluginTypeId),
    queryFn: ({ signal }) => apiClient.pluginPermissions.get(pluginTypeId, signal),
  })
  const missing = query.data?.missingRequiredCodes ?? []
  if (missing.length === 0) return null
  return (
    <Tooltip title={`Missing required permission(s): ${missing.join(', ')}`} placement="top">
      <Chip label="Permission missing" color="error" size="small" data-testid="required-missing-badge" />
    </Tooltip>
  )
}
