import { useId, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Alert as MuiAlert, Box, Button, Chip, Link as MuiLink, Menu, MenuItem, Stack, Typography } from '@mui/material'
import ArrowDropDownIcon from '@mui/icons-material/ArrowDropDown'
import ReactMarkdown from 'react-markdown'
import rehypeSanitize from 'rehype-sanitize'
import { Link as RouterLink, useLocation } from 'react-router-dom'
import type { Alert, AlertSnoozeDuration } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { docsLink, fixLink, type AlertLink } from './alertLinks'
import { SEVERITY_TONE } from './severity'
import { Timestamp } from '../../lib/Timestamp'

type AlertAction =
  | { kind: 'acknowledge' | 'silence' | 'unsnooze' | 'unsilence' }
  | { kind: 'snooze'; duration: AlertSnoozeDuration }

const SNOOZES: ReadonlyArray<{ duration: AlertSnoozeDuration; label: string }> = [
  { duration: '1h', label: 'Snooze 1 hour' },
  { duration: '1d', label: 'Snooze 1 day' },
  { duration: '7d', label: 'Snooze 7 days' },
]

function run(alertId: string, action: AlertAction) {
  switch (action.kind) {
    case 'snooze': return apiClient.alerts.snooze(alertId, action.duration)
    case 'acknowledge': return apiClient.alerts.acknowledge(alertId)
    case 'silence': return apiClient.alerts.silence(alertId)
    case 'unsnooze': return apiClient.alerts.unsnooze(alertId)
    case 'unsilence': return apiClient.alerts.unsilence(alertId)
  }
}

function FixHint({ alertId, hint }: { alertId: string; hint: string }) {
  return (
    <Box
      data-testid={`alert-${alertId}-hint`}
      sx={{
        '& p': { mt: 0, mb: 1 },
        '& a': { color: 'primary.main' },
        '& code': { bgcolor: 'action.hover', px: 0.5, py: 0.25, borderRadius: 0.5, fontFamily: 'monospace', fontSize: '0.85em' },
        fontSize: '0.92em',
        color: 'text.secondary',
      }}
    >
      <ReactMarkdown rehypePlugins={[rehypeSanitize]}>{hint}</ReactMarkdown>
    </Box>
  )
}

function Attribution({ alert }: { alert: Alert }) {
  const instanceId = alert.pluginInstanceId
  const { data } = useQuery({
    queryKey: queryKeys.pluginInstances,
    queryFn: ({ signal }) => apiClient.plugins.getInstances(signal),
    enabled: instanceId !== null,
    retry: false,
  })
  if (instanceId === null) return null
  const name = data?.find((instance) => instance.id === instanceId)?.pluginDisplayName
  const code = alert.parameters.code
  return (
    <Typography variant="caption" color="textSecondary" data-testid={`alert-${alert.id}-attribution`}>
      {[name ? `Raised by ${name}` : 'Raised by a plugin', code].filter(Boolean).join(' · ')}
    </Typography>
  )
}

function LinkText({ link, children }: { link: AlertLink; children: string }) {
  if (link.external) return <MuiLink href={link.href} target="_blank" rel="noopener noreferrer">{children}</MuiLink>
  return <MuiLink component={RouterLink} to={link.href}>{children}</MuiLink>
}

export function AlertRow({ alert }: { alert: Alert }) {
  const messageId = useId()
  const menuId = useId()
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  const queryClient = useQueryClient()
  const act = useMutation({
    mutationFn: (action: AlertAction) => run(alert.id, action),
    onError: () => undefined,
    onSettled: () => Promise.all([
      queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }),
      queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }),
    ]),
  })
  const { pathname } = useLocation()
  const fix = fixLink(alert)
  const docs = docsLink(alert)
  const snoozed = alert.suppressions.some((item) => item.mode === 'Snoozed')
  const silenced = alert.suppressions.some((item) => item.mode === 'Silenced')
  const choose = (action: AlertAction) => { setAnchor(null); act.mutate(action) }
  const items = [
    !alert.acknowledged && <MenuItem key="ack" disabled={act.isPending} onClick={() => choose({ kind: 'acknowledge' })}>Acknowledge</MenuItem>,
    ...SNOOZES.map(({ duration, label }) => (
      <MenuItem key={duration} disabled={act.isPending} onClick={() => choose({ kind: 'snooze', duration })}>{label}</MenuItem>
    )),
    snoozed && <MenuItem key="unsnooze" disabled={act.isPending} onClick={() => choose({ kind: 'unsnooze' })}>Unsnooze</MenuItem>,
    !silenced && <MenuItem key="silence" disabled={act.isPending} onClick={() => choose({ kind: 'silence' })}>Silence forever</MenuItem>,
    silenced && <MenuItem key="unsilence" disabled={act.isPending} onClick={() => choose({ kind: 'unsilence' })}>Unsilence</MenuItem>,
  ].filter(Boolean)
  return (
    <Stack component="article" aria-labelledby={messageId} spacing={0.5}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
        <Chip size="small" color={SEVERITY_TONE[alert.severity]} variant={alert.severity === 'Critical' ? 'filled' : 'outlined'} label={alert.severity} sx={{ flexShrink: 0, mt: '1px' }} />
        <Typography id={messageId} sx={{ minWidth: 0, overflowWrap: 'anywhere' }}>{alert.message}</Typography>
      </Stack>
      {(alert.state === 'Resolved' || alert.acknowledged || snoozed || silenced || (alert.state === 'Open' && !alert.active && alert.lifecycle === 'Event')) && (
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', rowGap: 0.5 }}>
          {alert.state === 'Resolved' && <Chip size="small" variant="outlined" label="Resolved" />}
          {alert.state === 'Open' && !alert.active && alert.lifecycle === 'Event' && !alert.acknowledged && (
            <Chip size="small" variant="outlined" label="Past event: acknowledge to close" />
          )}
          {alert.acknowledged && <Chip size="small" variant="outlined" label="Acknowledged" />}
          {snoozed && <Chip size="small" variant="outlined" label="Snoozed" />}
          {silenced && <Chip size="small" variant="outlined" label="Silenced" />}
        </Stack>
      )}
      <Attribution alert={alert} />
      {alert.occurrenceCount > 1 && (
        <Typography variant="caption" color="textSecondary" data-testid={`alert-${alert.id}-count`}>
          ×{alert.occurrenceCount} · first <Timestamp value={alert.firstSeenAtUtc} /> · last <Timestamp value={alert.lastSeenAtUtc} />
        </Typography>
      )}
      {alert.fixHint && <FixHint alertId={alert.id} hint={alert.fixHint} />}
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
        {fix && fix.href !== pathname && <LinkText link={fix}>Fix</LinkText>}
        {docs && <LinkText link={docs}>Documentation</LinkText>}
        {alert.canAct && <>
          <Button
            size="small"
            aria-label={`Actions for ${alert.message}`}
            aria-haspopup="menu"
            aria-expanded={anchor !== null}
            aria-controls={anchor ? menuId : undefined}
            disabled={act.isPending}
            variant="outlined"
            color="inherit"
            endIcon={<ArrowDropDownIcon />}
            onClick={(event) => setAnchor(event.currentTarget)}
          >
            Actions
          </Button>
          <Menu id={menuId} anchorEl={anchor} open={anchor !== null} onClose={() => setAnchor(null)}>{items}</Menu>
        </>}
      </Stack>
      {act.isError && <MuiAlert severity="error">{act.error instanceof Error ? act.error.message : 'The action failed.'}</MuiAlert>}
    </Stack>
  )
}
