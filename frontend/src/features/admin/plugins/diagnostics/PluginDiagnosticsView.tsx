import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { useMemo } from 'react'
import ReactMarkdown from 'react-markdown'
import rehypeSanitize from 'rehype-sanitize'
import remarkGfm from 'remark-gfm'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { DiagnosticsViewDescriptor, PluginDiagnosticsResponse } from '../../../../contracts/pluginContracts'

export interface PluginDiagnosticsViewProps {
  instanceId: string
}

export function PluginDiagnosticsView({ instanceId }: PluginDiagnosticsViewProps) {
  const diagnosticsQuery = useQuery({
    queryKey: queryKeys.pluginDiagnosticsView(instanceId),
    queryFn: () => apiClient.pluginDiagnostics.getView(instanceId),
  })
  const allowlistQuery = useQuery({
    queryKey: queryKeys.pluginDiagnosticsIframeAllowlist,
    queryFn: () => apiClient.pluginDiagnostics.getIframeAllowlist(),
    staleTime: 5 * 60 * 1000,
  })

  if (diagnosticsQuery.isPending) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (diagnosticsQuery.isError) {
    return <Alert severity="error">{diagnosticsQuery.error.message}</Alert>
  }

  const payload = diagnosticsQuery.data
  const allowlist = allowlistQuery.data?.instanceIds ?? []

  return (
    <Stack spacing={2}>
      <DiagnosticsHeader payload={payload} />
      {payload.view ? (
        <PluginDiagnosticsRenderer
          instanceId={instanceId}
          descriptor={payload.view}
          iframeAllowlist={allowlist}
        />
      ) : (
        <Typography variant="body2" color="textSecondary">
          This plugin does not contribute a diagnostics view.
        </Typography>
      )}
    </Stack>
  )
}

function DiagnosticsHeader({ payload }: { payload: PluginDiagnosticsResponse }) {
  return (
    <Paper variant="outlined" sx={{ p: 2 }}>
      <Stack direction="row" spacing={4} sx={{ flexWrap: 'wrap' }}>
        <HeaderField label="Plugin" value={payload.displayName} />
        <HeaderField label="Type" value={payload.pluginTypeId} />
        <HeaderField label="Version" value={payload.version ?? 'unknown'} />
        <HeaderField label="Health" value={payload.currentHealth} />
        {payload.healthReplicaId ? (
          <HeaderField label="Health reported by" value={payload.healthReplicaId} />
        ) : null}
        {payload.faultedReason ? (
          <HeaderField label="Faulted" value={payload.faultedReason} />
        ) : null}
      </Stack>
    </Paper>
  )
}

function HeaderField({ label, value }: { label: string; value: string }) {
  return (
    <Box>
      <Typography variant="caption" color="textSecondary">
        {label}
      </Typography>
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        {value}
      </Typography>
    </Box>
  )
}

interface PluginDiagnosticsRendererProps {
  instanceId: string
  descriptor: DiagnosticsViewDescriptor
  iframeAllowlist: readonly string[]
}

export function PluginDiagnosticsRenderer({
  instanceId,
  descriptor,
  iframeAllowlist,
}: PluginDiagnosticsRendererProps) {
  const kind = descriptor.componentKind
  if (kind === 'Markdown') {
    return <MarkdownView payload={descriptor.payload} />
  }
  if (kind === 'KeyValue' || kind === 'KeyValueTable') {
    return <KeyValueView payload={descriptor.payload} />
  }
  if (kind === 'Iframe') {
    const allowed = iframeAllowlist.includes(instanceId)
    if (!allowed) {
      return (
        <Alert severity="info" data-testid="iframe-disabled-notice">
          Iframe view disabled for this plugin
        </Alert>
      )
    }
    return <IframeView payload={descriptor.payload} />
  }
  return (
    <Alert severity="warning">
      View descriptor of kind &quot;{kind}&quot; is not supported by this client.
    </Alert>
  )
}

function MarkdownView({ payload }: { payload: string }) {
  return (
    <Paper variant="outlined" sx={{ p: 2 }} data-testid="diagnostics-view-markdown">
      <ReactMarkdown remarkPlugins={[remarkGfm]} rehypePlugins={[rehypeSanitize]}>
        {payload}
      </ReactMarkdown>
    </Paper>
  )
}

function KeyValueView({ payload }: { payload: string }) {
  const rows = useMemo(() => parseKeyValuePayload(payload), [payload])
  if (rows === null) {
    return (
      <Alert severity="warning">
        Could not parse key/value payload — expected a JSON object.
      </Alert>
    )
  }
  return (
    <TableContainer
      component={Paper}
      variant="outlined"
      data-testid="diagnostics-view-key-value"
    >
      <Table size="small">
        <TableBody>
          {rows.map(([k, v]) => (
            <TableRow key={k}>
              <TableCell sx={{ fontWeight: 600, width: '30%' }}>{k}</TableCell>
              <TableCell sx={{ wordBreak: 'break-all' }}>{v}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </TableContainer>
  )
}

function IframeView({ payload }: { payload: string }) {
  const isUrl = /^https:\/\//i.test(payload.trim())
  if (isUrl) {
    return (
      <Box sx={{ width: '100%', height: 480, border: '1px solid', borderColor: 'divider' }} data-testid="diagnostics-view-iframe">
        <iframe
          title="Plugin diagnostics view"
          src={payload}
          sandbox=""
          style={{ width: '100%', height: '100%', border: 'none' }}
        />
      </Box>
    )
  }
  return (
    <Box sx={{ width: '100%', height: 480, border: '1px solid', borderColor: 'divider' }} data-testid="diagnostics-view-iframe">
      <iframe
        title="Plugin diagnostics view"
        srcDoc={payload}
        sandbox=""
        style={{ width: '100%', height: '100%', border: 'none' }}
      />
    </Box>
  )
}

function parseKeyValuePayload(raw: string): Array<[string, string]> | null {
  try {
    const parsed = JSON.parse(raw) as unknown
    if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
      return null
    }
    return Object.entries(parsed as Record<string, unknown>).map(([k, v]) => [k, stringifyValue(v)])
  } catch {
    return null
  }
}

function stringifyValue(v: unknown): string {
  if (v === null || v === undefined) return ''
  if (typeof v === 'string') return v
  if (typeof v === 'number' || typeof v === 'boolean') return String(v)
  try {
    return JSON.stringify(v)
  } catch {
    return typeof v === 'bigint' ? v.toString() : '[unserialisable value]'
  }
}
