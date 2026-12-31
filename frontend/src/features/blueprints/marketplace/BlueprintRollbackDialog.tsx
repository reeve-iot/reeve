import { useYankedConfirm } from '../../ui/useYankedConfirm'
import Chip from '@mui/material/Chip'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import List from '@mui/material/List'
import ListItemButton from '@mui/material/ListItemButton'
import ListItemText from '@mui/material/ListItemText'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { BlueprintRollbackResponse } from '../../../contracts/blueprintContracts'
import type { InstalledBlueprint } from '../../../contracts/generated/blueprints'
import { WorkflowSaveAnswerSummary } from '../../automations/WorkflowSaveAnswerSummary'
import { DroppedSecretsNotice } from '../../automations/DroppedSecretsNotice'
import { ScriptApprovalCheckbox } from '../ScriptApprovalCheckbox'
import { Timestamp } from '../../../lib/Timestamp'

interface Props {
  open: boolean
  installed: InstalledBlueprint
  onClose: () => void
  onRolledBack: (toVersion: string) => void
}

export function BlueprintRollbackDialog({ open, installed, onClose, onRolledBack }: Props) {
  const queryClient = useQueryClient()
  const [selectedVersion, setSelectedVersion] = useState<string | null>(null)
  const [rollbackError, setRollbackError] = useState<string | null>(null)
  const [scriptApproved, setScriptApproved] = useState(false)
  const [unpublished, setUnpublished] = useState<BlueprintRollbackResponse | null>(null)

  const versionsQuery = useQuery({
    queryKey: queryKeys.blueprintMarketplaceVersions(installed.repositoryId, installed.blueprintSlug),
    queryFn: ({ signal }) =>
      apiClient.blueprints.getMarketplaceVersions(installed.repositoryId, installed.blueprintSlug, signal),
    enabled: open,
  })

  const detailsQuery = useQuery({
    queryKey: queryKeys.blueprintDetails(installed.repositoryId, installed.blueprintSlug),
    queryFn: ({ signal }) =>
      apiClient.blueprints.getBlueprintDetails(installed.repositoryId, installed.blueprintSlug, signal),
    enabled: open,
  })
  const showScriptApproval = detailsQuery.data?.trustLevel === 'Community'

  const canRollback = !!selectedVersion && (!showScriptApproval || scriptApproved)

  const rollbackMutation = useMutation({
    mutationFn: (version: string) =>
      apiClient.blueprints.rollbackMarketplaceBlueprint(
        installed.repositoryId,
        installed.blueprintSlug,
        version,
        showScriptApproval && scriptApproved ? true : undefined,
      ),
    onSuccess: (res) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintMarketplace() })
      if ((res.outcome === 'Published' || res.outcome === 'Unchanged') && res.droppedSecrets.length === 0) onRolledBack(res.toVersion)
      else setUnpublished(res)
    },
    onError: (err: unknown) => {
      const msg = err instanceof Error ? err.message : 'Rollback failed'
      setRollbackError(msg)
    },
  })

  const priorVersions = (versionsQuery.data ?? [])
    .filter((v) => v.isInstalled && v.version !== installed.installedVersion && !v.isSoftDeleted)
    .sort((a, b) => {
      if (!a.installedAtUtc && !b.installedAtUtc) return 0
      if (!a.installedAtUtc) return 1
      if (!b.installedAtUtc) return -1
      return b.installedAtUtc.localeCompare(a.installedAtUtc)
    })

  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()
  const rollback = () => {
    if (!selectedVersion) return
    const yanked = priorVersions.some((v) => v.version === selectedVersion && v.yanked)
    confirmIfYanked(yanked, selectedVersion, () => rollbackMutation.mutate(selectedVersion))
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Rollback: {installed.blueprintName}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="textSecondary">
            Current version: <strong>{installed.installedVersion}</strong>
          </Typography>
          <Alert severity="warning">
            Rolling back will create a new workflow from the prior version snapshot.
            Downstream workflows referencing this blueprint may need re-validation.
          </Alert>
          {versionsQuery.isLoading && <CircularProgress size={24} />}
          {versionsQuery.isError && (
            <Alert severity="error">Failed to load version history</Alert>
          )}
          {!versionsQuery.isLoading && priorVersions.length === 0 && (
            <Typography variant="body2" color="textSecondary">
              No prior versions available for rollback.
            </Typography>
          )}
          {priorVersions.length > 0 && (
            <>
              <Typography variant="subtitle2">Select target version:</Typography>
              <List dense disablePadding>
                {priorVersions.map((v) => (
                  <ListItemButton
                    key={v.version}
                    selected={selectedVersion === v.version}
                    onClick={() => setSelectedVersion(v.version)}
                  >
                    <ListItemText
                      primary={v.version}
                      secondary={
                        v.installedAtUtc
                          ? <>Installed: <Timestamp value={v.installedAtUtc} /></>
                          : undefined
                      }
                    />
                    {v.yanked && <Chip label="Yanked" size="small" color="warning" />}
                  </ListItemButton>
                ))}
              </List>
            </>
          )}
          {showScriptApproval && (
            <ScriptApprovalCheckbox checked={scriptApproved} onChange={setScriptApproved} />
          )}
          {rollbackError && <Alert severity="error">{rollbackError}</Alert>}
          {unpublished && (unpublished.outcome === 'Published' || unpublished.outcome === 'Unchanged' ? (
            <Alert severity="success">Rolled back to {unpublished.toVersion}.</Alert>
          ) : (
            <WorkflowSaveAnswerSummary
              title={`Rolled back to ${unpublished.toVersion}, not running yet`}
              outcome={unpublished.outcome}
              versionNumber={unpublished.versionNumber}
              diagnostics={unpublished.diagnostics}
              workflowId={unpublished.workflowId}
            />
          ))}
          {unpublished && <DroppedSecretsNotice drops={unpublished.droppedSecrets} workflowId={unpublished.workflowId} />}
        </Stack>
      </DialogContent>
      <DialogActions>
        {unpublished ? (
          <Button variant="contained" onClick={() => onRolledBack(unpublished.toVersion)}>
            Done
          </Button>
        ) : (
        <>
        <Button onClick={onClose} disabled={rollbackMutation.isPending}>
          Cancel
        </Button>
        <Button
          variant="contained"
          color="warning"
          onClick={rollback}
          disabled={!canRollback || rollbackMutation.isPending}
          startIcon={rollbackMutation.isPending ? <CircularProgress size={16} /> : null}
        >
          Rollback to {selectedVersion ?? '...'}
        </Button>
        </>
        )}
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
