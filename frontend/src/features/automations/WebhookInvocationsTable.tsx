import { useState } from 'react'
import { useQuery, useMutation } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Chip from '@mui/material/Chip'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { Timestamp } from '../../lib/Timestamp'

interface WebhookInvocationsTableProps {
  webhookId: string
}

export function WebhookInvocationsTable({ webhookId }: WebhookInvocationsTableProps) {
  const [pendingIds, setPendingIds] = useState<Set<string>>(new Set())
  const [lastError, setLastError] = useState<string | null>(null)

  const invocationsQuery = useQuery({
    queryKey: queryKeys.webhookInvocations(webhookId),
    queryFn: () => apiClient.automations.webhooks.getInvocations(webhookId, 50),
  })

  const replayMutation = useMutation({
    mutationFn: (invocationId: string) =>
      apiClient.automations.webhooks.replay(webhookId, invocationId),
    onMutate: (invocationId) => {
      setPendingIds((prev) => new Set(prev).add(invocationId))
      setLastError(null)
    },
    onSettled: (_, __, invocationId) => {
      setPendingIds((prev) => {
        const next = new Set(prev)
        next.delete(invocationId)
        return next
      })
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.webhookInvocations(webhookId) })
    },
    onError: () => {
      setLastError('Failed to replay invocation')
    },
  })

  const statusColor = (code: number): 'error' | 'warning' | 'success' | 'info' => {
    if (code >= 200 && code < 300) return 'success'
    if (code >= 400 && code < 500) return 'warning'
    if (code >= 500) return 'error'
    return 'info'
  }

  if (invocationsQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 2 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  const invocations = invocationsQuery.data ?? []

  return (
    <Box>
      <Typography variant="subtitle2" sx={{ mb: 2 }}>
        Recent Invocations (last 50)
      </Typography>
      {invocations.length === 0 ? (
        <Alert severity="info" sx={{ mb: 2 }}>
          No invocations yet
        </Alert>
      ) : (
        <TableContainer>
          <Table size="small">
            <TableHead>
              <TableRow sx={{ backgroundColor: 'surface.inset' }}>
                <TableCell>Timestamp</TableCell>
                <TableCell>Source IP</TableCell>
                <TableCell>Status</TableCell>
                <TableCell width="15%">Action</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {invocations.map((invocation) => {
                const isPending = pendingIds.has(invocation.id)
                return (
                  <TableRow key={invocation.id}>
                    <TableCell sx={{ fontSize: '0.875rem' }}>
                      <Timestamp value={invocation.timestamp} variant="precise" fallback="N/A" />
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: '0.875rem' }}>
                      {invocation.sourceIp ?? 'Unknown'}
                    </TableCell>
                    <TableCell>
                      <Chip
                        label={invocation.statusCode}
                        size="small"
                        color={statusColor(invocation.statusCode)}
                        variant="outlined"
                      />
                    </TableCell>
                    <TableCell>
                      <Button
                        size="small"
                        variant="outlined"
                        onClick={() => replayMutation.mutate(invocation.id)}
                        disabled={isPending}
                      >
                        {isPending ? (
                          <CircularProgress size={16} sx={{ mr: 1 }} />
                        ) : null}
                        Replay
                      </Button>
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}
      {lastError && (
        <Alert severity="error" sx={{ mt: 2 }}>
          {lastError}
        </Alert>
      )}
    </Box>
  )
}
