import React, { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Paper from '@mui/material/Paper'
import Skeleton from '@mui/material/Skeleton'
import Alert from '@mui/material/Alert'
import IconButton from '@mui/material/IconButton'
import FileCopyIcon from '@mui/icons-material/FileCopy'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { usePermissions } from '../auth/authStore'
import { WebhookInvocationsTable } from './WebhookInvocationsTable'
import type { WebhookResponse } from '../../contracts/generated/automations'
import { PageTabs } from '../layout/PageTabs'
import { WORKFLOW_TABS } from '../layout/pageTabsConfig'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'

interface ExpandedRow {
  webhookId: string
  expanded: boolean
}

export function WebhooksPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('automations.manage')
  const [expandedRows, setExpandedRows] = useState<ExpandedRow[]>([])
  const [copiedId, setCopiedId] = useState<string | null>(null)

  const webhooksQuery = useQuery({
    queryKey: queryKeys.webhooks,
    queryFn: () => apiClient.automations.webhooks.list(),
    enabled: canManage,
  })

  const toggleExpand = (webhookId: string) => {
    setExpandedRows((prev) => {
      const exists = prev.some((r) => r.webhookId === webhookId)
      if (exists) {
        return prev.filter((r) => r.webhookId !== webhookId)
      }
      return [...prev, { webhookId, expanded: true }]
    })
  }

  const copyToClipboard = async (url: string, id: string) => {
    try {
      await navigator.clipboard.writeText(url)
      setCopiedId(id)
      setTimeout(() => setCopiedId(null), 2000)
    } catch {
    }
  }

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
        <Alert severity="error">
          You do not have permission to view webhooks
        </Alert>
      </Box>
    )
  }

  if (webhooksQuery.isLoading) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
        <Stack spacing={2}>
          <Skeleton variant="rectangular" height={60} />
          <Skeleton variant="rectangular" height={300} />
        </Stack>
      </Box>
    )
  }

  const webhooks = webhooksQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
      <Box sx={{ mb: 3 }}>
        <PageHeader title="Webhooks" subtitle="URLs that start an automation when called." />
      </Box>

      {webhooks.length === 0 ? (
        <Alert severity="info">
          No webhooks configured. Create an automation with a webhook trigger to get started.
        </Alert>
      ) : (
        <TableContainer component={Paper}>
          <Table>
            <TableHead>
              <TableRow sx={{ backgroundColor: 'surface.inset' }}>
                <TableCell width="5%" />
                <TableCell>Label</TableCell>
                <TableCell>URL</TableCell>
                <TableCell width="15%">Total invocations</TableCell>
                <TableCell width="20%">Last invoked</TableCell>
                <TableCell width="10%">Copy</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {webhooks.map((webhook: WebhookResponse) => {
                const isExpanded = expandedRows.some((r) => r.webhookId === webhook.id && r.expanded)
                return (
                  <React.Fragment key={webhook.id}>
                    <TableRow>
                      <TableCell>
                        <IconButton
                          size="small"
                          aria-label={`Toggle invocations for ${webhook.label}`}
                          onClick={() => toggleExpand(webhook.id)}
                          sx={{
                            transform: isExpanded ? 'rotate(180deg)' : 'rotate(0deg)',
                            transition: 'transform 0.2s',
                          }}
                        >
                          <ExpandMoreIcon fontSize="small" />
                        </IconButton>
                      </TableCell>
                      <TableCell>{webhook.label}</TableCell>
                      <TableCell sx={{ fontFamily: 'monospace', fontSize: '0.85rem' }}>
                        {webhook.fullUrl}
                      </TableCell>
                      <TableCell>{webhook.totalInvocations}</TableCell>
                      <TableCell>
                        <Timestamp value={webhook.lastInvokedAt} fallback="Never" />
                      </TableCell>
                      <TableCell>
                        <IconButton
                          size="small"
                          aria-label={`Copy URL for ${webhook.label}`}
                          onClick={() => copyToClipboard(webhook.fullUrl, webhook.id)}
                          color={copiedId === webhook.id ? 'success' : 'default'}
                        >
                          <FileCopyIcon fontSize="small" />
                        </IconButton>
                      </TableCell>
                    </TableRow>
                    {isExpanded && (
                      <TableRow>
                        <TableCell colSpan={6} sx={{ p: 2, backgroundColor: 'surface.inset' }}>
                          <WebhookInvocationsTable webhookId={webhook.id} />
                        </TableCell>
                      </TableRow>
                    )}
                  </React.Fragment>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}
    </Box>
  )
}
