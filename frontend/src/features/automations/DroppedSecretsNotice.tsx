import { Alert, AlertTitle, Box, Typography } from '@mui/material'
import type { DroppedWorkflowSecretResponse } from '../../contracts/generated/automations'

function describeReason(reason: string): string {
  if (reason === 'masked') return 'the file held only a masked value (***)'
  if (reason === 'foreign-protected') return 'it was protected for another workflow and cannot be carried over'
  if (reason === 'codec-missing') return 'this installation has no secret protection configured'
  if (reason.startsWith('protect-refused: ')) return `it could not be protected: ${reason.slice('protect-refused: '.length)}`
  if (reason.startsWith('reference-refused: ')) return `the secret reference was not allowed: ${reason.slice('reference-refused: '.length)}`
  return reason
}

function describeSite(drop: DroppedWorkflowSecretResponse): string {
  const nested = drop.canvasPath === '' ? '' : ' in a nested canvas'
  const edge = drop.edgeId === null ? '' : ` on the edge '${drop.edgeId}'`
  const kind = drop.input === 'Headers' ? 'header' : 'entry'
  return `${kind} '${drop.key}' of input '${drop.input}' on block '${drop.nodeId}'${nested}${edge}`
}

export function DroppedSecretsNotice({
  drops,
  workflowName,
}: {
  drops: readonly DroppedWorkflowSecretResponse[]
  workflowName?: string | null
}) {
  if (drops.length === 0) return null
  const noun = drops.length === 1 ? 'secret value was' : 'secret values were'
  return (
    <Alert severity="warning" data-testid="dropped-secrets">
      <AlertTitle>{`${drops.length} ${noun} not imported — enter ${drops.length === 1 ? 'it' : 'them'} again in the editor`}</AlertTitle>
      <Box component="ul" sx={{ m: 0, pl: 2.5 }}>
        {drops.map((drop, i) => (
          <Typography key={`${drop.nodeId}:${drop.input}:${drop.key}:${drop.edgeId ?? ''}:${i}`} component="li" variant="body2">
            {workflowName ? `${workflowName}: ` : ''}
            {describeSite(drop)}: {describeReason(drop.reason)}.
          </Typography>
        ))}
      </Box>
    </Alert>
  )
}
