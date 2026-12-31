import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import AddIcon from '@mui/icons-material/Add'
import DeleteOutlineIcon from '@mui/icons-material/Delete'
import EditOutlinedIcon from '@mui/icons-material/Edit'
import WarningAmberOutlinedIcon from '@mui/icons-material/WarningAmber'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import {
  type CreateHelperRequest,
  type DateTimeHelperConfig,
  describeHelperEvaluationStatus,
  formatHelperValueForDisplay,
  formatInstantForDisplay,
  type Helper,
  isHelperEvaluationBroken,
  parseHelperConfig,
  type UpdateHelperRequest,
} from '../../contracts/helperContracts'
import { HelperFormDialog } from './HelperFormDialog'
import { mentionsId, referenceNames } from './helperReferences'
import { useHelperSchema } from './useHelperSchema'
import { PageTabs } from '../layout/PageTabs'
import { AUTOMATION_TABS } from '../layout/pageTabsConfig'
import { helperQueryOptions, useHelperRealtime } from './helperRealtime'

export function HelpersPage() {
  const queryClient = useQueryClient()
  useHelperRealtime()

  const helpersQuery = useQuery({
    queryKey: queryKeys.helpers(null),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
  })

  const schema = useHelperSchema(
    helpersQuery.data?.some((helper) => mentionsId(helper.lastEvaluationDetail ?? '')) ?? false,
  )
  const named = referenceNames(schema)

  const [createOpen, setCreateOpen] = useState(false)
  const [editTarget, setEditTarget] = useState<Helper | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<Helper | null>(null)
  const [mutationError, setMutationError] = useState<string | null>(null)

  const handleMutationError = (error: Error) => setMutationError(error.message)

  const createMutation = useMutation({
    mutationFn: (payload: CreateHelperRequest) => apiClient.helpers.create(payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setCreateOpen(false)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, payload }: { id: string; payload: UpdateHelperRequest }) =>
      apiClient.helpers.update(id, payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setEditTarget(null)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.helpers.delete(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setDeleteTarget(null)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const helpers = helpersQuery.data ?? []
  const standalone = helpers.filter((helper) => helper.attachedToLogicalDeviceId === null)

  return (
    <Stack spacing={3} sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
      <PageTabs tabs={AUTOMATION_TABS} ariaLabel="Automations sections" />
      <PageHeader
        title="Helpers"
        subtitle="Persistent values that live alongside devices."
        help="Boolean, number and counter values. Address them from expressions as ${helper.<name>} and trigger workflows on their changes."
        primaryAction={
          <Button variant="contained" startIcon={<AddIcon />} onClick={() => setCreateOpen(true)} data-testid="create-helper-button">
            Create helper
          </Button>
        }
      />

      {helpersQuery.error ? <Alert severity="error">{helpersQuery.error.message}</Alert> : null}

      <Paper variant="outlined" sx={{ borderRadius: 3 }}>
        <Box sx={{ p: 2.5 }}>
          <Typography variant="h6" sx={{ fontWeight: 700 }}>
            Standalone helpers
          </Typography>
          <Typography variant="body2" color="textSecondary">
            Helpers attached to a logical device appear under that device's detail page.
          </Typography>
        </Box>
        <Divider />

        {standalone.length === 0 && !helpersQuery.isLoading ? (
          <Box sx={{ p: 3 }}>
            <Alert severity="info" variant="outlined">
              No helpers yet. Create one to share state across workflows.
            </Alert>
          </Box>
        ) : null}

        <Stack divider={<Divider flexItem />}>
          {standalone.map((helper) => (
            <Box key={helper.id} sx={{ px: 2.5, py: 2 }} data-testid={`helper-row-${helper.name}`}>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ justifyContent: 'space-between' }}>
                <Box sx={{ minWidth: 0 }}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 0.5 }}>
                    <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
                      {helper.displayName}
                    </Typography>
                    <Chip label={helper.type} size="small" color="primary" variant="outlined" />
                    {isHelperEvaluationBroken(helper) && (
                      <Tooltip title={describeHelperEvaluationStatus(helper) ?? ''}>
                        <Chip
                          label="Not updating"
                          size="small"
                          color="warning"
                          variant="outlined"
                          icon={<WarningAmberOutlinedIcon />}
                          data-testid={`helper-broken-${helper.name}`}
                        />
                      </Tooltip>
                    )}
                  </Stack>
                  <Typography variant="body2" color="textSecondary">
                    Slug: <code>{helper.name}</code>
                  </Typography>
                  <Typography variant="body2" color="textSecondary">
                    Current value:{' '}
                    <strong>
                      {helper.type === 'DateTime'
                        ? formatInstantForDisplay(helper.valueJson, (parseHelperConfig(helper.configJson) as DateTimeHelperConfig).precision)
                        : formatHelperValueForDisplay(helper.valueJson)}
                    </strong>
                  </Typography>
                  {isHelperEvaluationBroken(helper) && helper.lastEvaluationDetail && (
                    <Typography variant="caption" color="warningText" sx={{ display: 'block' }}>
                      {named.text(helper.lastEvaluationDetail)}
                    </Typography>
                  )}
                </Box>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
                  <Button size="small" variant="outlined" startIcon={<EditOutlinedIcon />} onClick={() => setEditTarget(helper)}>
                    Edit
                  </Button>
                  <IconButton color="error" aria-label={`Delete ${helper.name}`} onClick={() => setDeleteTarget(helper)}>
                    <DeleteOutlineIcon />
                  </IconButton>
                </Stack>
              </Stack>
            </Box>
          ))}
        </Stack>
      </Paper>

      <HelperFormDialog
        open={createOpen}
        mode="create"
        isPending={createMutation.isPending}
        errorMessage={mutationError}
        onClose={() => { setCreateOpen(false); setMutationError(null) }}
        onSubmitCreate={(payload) => createMutation.mutate(payload)}
        onSubmitUpdate={() => undefined}
      />

      <HelperFormDialog
        open={editTarget !== null}
        mode="edit"
        initial={editTarget}
        isPending={updateMutation.isPending}
        errorMessage={mutationError}
        onClose={() => { setEditTarget(null); setMutationError(null) }}
        onSubmitCreate={() => undefined}
        onSubmitUpdate={(payload) => editTarget && updateMutation.mutate({ id: editTarget.id, payload })}
      />

      <Dialog open={deleteTarget !== null} onClose={() => setDeleteTarget(null)}>
        <DialogTitle>Delete helper</DialogTitle>
        <DialogContent>
          <Typography variant="body2" color="textSecondary">
            Remove helper <strong>{deleteTarget?.displayName}</strong>? Workflows and dashboards referencing it will fail to resolve until the reference is fixed.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteTarget(null)} disabled={deleteMutation.isPending}>
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)}
            disabled={deleteMutation.isPending}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
