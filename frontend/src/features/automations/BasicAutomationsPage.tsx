import { useId, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Paper from '@mui/material/Paper'
import Skeleton from '@mui/material/Skeleton'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'

import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { StatusPill } from '../ui/StatusPill'
import { AutomationHoldList } from './AutomationHoldList'
import type { AutomationResponse, AutomationSummaryResponse } from '../../contracts/automationContracts'

const PAGE_TITLE = 'Automations'
const PAGE_SUBTITLE = 'Things your home does on its own.'
const EMPTY_TITLE = 'No automations yet'
const EMPTY_BODY = 'Automations set up for your home will appear here.'
const ERROR_LABEL = 'Automations could not be loaded.'
const TOGGLE_ERROR = 'That could not be changed. Please try again.'

function withToggled(held: AutomationSummaryResponse, saved: AutomationResponse): AutomationSummaryResponse {
  return {
    ...held,
    isEnabled: saved.isEnabled,
    isSwitchedOn: saved.isSwitchedOn,
    holds: saved.holds,
    modelDisabled: saved.modelDisabled,
    disabledReason: saved.disabledReason,
    updatedAtUtc: saved.updatedAtUtc,
  }
}

export function BasicAutomationsPage() {
  const [toggleError, setToggleError] = useState(false)

  const automationsQuery = useQuery({
    queryKey: queryKeys.automations,
    queryFn: ({ signal }) => apiClient.automations.list(signal),
  })

  const setEnabledMutation = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiClient.automations.setEnabled(id, { isEnabled: enabled }),
    onError: () => setToggleError(true),
    onSuccess: (saved) => {
      queryClient.setQueryData(queryKeys.automations, (held: AutomationSummaryResponse[] | undefined) =>
        held?.map((item) => (item.id === saved.id ? withToggled(item, saved) : item)))
      queryClient.setQueryData(queryKeys.automation(saved.id), (held: AutomationResponse | undefined) => held && saved)
    },
  })

  const automations = automationsQuery.data ?? []

  return (
    <Box sx={(theme) => ({ p: theme.reeve.space.page, ...contentWidthSx(theme) })}>
      <Box sx={{ mb: 3 }}>
        <PageHeader title={PAGE_TITLE} subtitle={PAGE_SUBTITLE} />
      </Box>

      {automationsQuery.isPending && (
        <Stack spacing={1.5}>
          {[1, 2, 3].map((i) => (
            <Skeleton key={i} variant="rectangular" height={72} sx={(theme) => ({ borderRadius: theme.reeve.radius.panel })} />
          ))}
        </Stack>
      )}

      {automationsQuery.isError && <Alert severity="error">{ERROR_LABEL}</Alert>}

      {automationsQuery.isSuccess && automations.length === 0 && (
        <Paper variant="outlined" sx={{ p: 6, textAlign: 'center', bgcolor: 'background.default' }}>
          <Typography variant="h6" color="textSecondary" gutterBottom>
            {EMPTY_TITLE}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {EMPTY_BODY}
          </Typography>
        </Paper>
      )}

      {automationsQuery.isSuccess && automations.length > 0 && (
        <Stack spacing={1.5}>
          {automations.map((automation) => (
            <BasicAutomationRow
              key={automation.id}
              automation={automation}
              onToggle={(enabled) => {
                setToggleError(false)
                setEnabledMutation.mutate({ id: automation.id, enabled })
              }}
            />
          ))}
        </Stack>
      )}

      <Snackbar
        open={toggleError}
        autoHideDuration={4000}
        onClose={() => setToggleError(false)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert onClose={() => setToggleError(false)} severity="error" variant="filled">
          {TOGGLE_ERROR}
        </Alert>
      </Snackbar>
    </Box>
  )
}

interface BasicAutomationRowProps {
  automation: AutomationSummaryResponse
  onToggle: (enabled: boolean) => void
}

function BasicAutomationRow({ automation, onToggle }: BasicAutomationRowProps) {
  const holdsId = useId()
  return (
    <Card variant="outlined" data-testid="basic-automation-row">
      <CardContent
        sx={{ display: 'flex', alignItems: 'center', gap: 2, '&:last-child': { pb: 2 } }}
      >
        <Box sx={{ minWidth: 0, flexGrow: 1 }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 600, lineHeight: 1.3 }}>
            {automation.name}
          </Typography>
          {automation.description && (
            <Typography variant="body2" color="textSecondary" sx={{ mt: 0.25 }}>
              {automation.description}
            </Typography>
          )}
          {automation.holds.length > 0 && (
            <Box sx={{ mt: 0.5 }}>
              <AutomationHoldList id={holdsId} holds={automation.holds} />
            </Box>
          )}
          {Math.max(automation.missingReferenceCount, automation.brokenTriggerCount) > 0 && (
            <Box sx={{ mt: 0.5 }}>
              <StatusPill tone="warning">Uses something that was removed</StatusPill>
            </Box>
          )}
        </Box>
        <Switch
          checked={automation.isSwitchedOn}
          onChange={(event) => onToggle(event.target.checked)}
          slotProps={{
            input: {
              'aria-label': automation.isSwitchedOn
                ? `Turn off ${automation.name}`
                : `Turn on ${automation.name}`,
              'aria-describedby': automation.holds.length > 0 ? holdsId : undefined,
            },
          }}
        />
      </CardContent>
    </Card>
  )
}
