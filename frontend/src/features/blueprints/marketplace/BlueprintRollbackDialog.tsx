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
import type { BlueprintInputDefinition, BlueprintInputValue, BlueprintRollbackResponse } from '../../../contracts/blueprintContracts'
import type { InstalledBlueprint } from '../../../contracts/generated/blueprints'
import { WorkflowSaveAnswerSummary } from '../../automations/WorkflowSaveAnswerSummary'
import { DroppedSecretsNotice } from '../../automations/DroppedSecretsNotice'
import { ScriptApprovalCheckbox } from '../ScriptApprovalCheckbox'
import { DraftDiscardConfirm } from '../DraftDiscardConfirm'
import { BlueprintInputForm } from '../BlueprintInputForm'
import { areBindingsComplete, draftDiscardAsked, initialBindings, parseBindings, rollbackInputsAsked } from '../blueprintInputUtils'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { Timestamp } from '../../../lib/Timestamp'

interface Props {
  open: boolean
  installed: InstalledBlueprint
  onClose: () => void
  onRolledBack: (toVersion: string) => void
}

export function BlueprintRollbackDialog({ open, installed, onClose, onRolledBack }: Props) {
  const queryClient = useQueryClient()
  const [pickedInstallationId, setPickedInstallationId] = useState<string | null>(null)
  const [draftDiscardPromptShown, setDraftDiscardPromptShown] = useState(false)
  const [draftDiscardConfirmed, setDraftDiscardConfirmed] = useState(false)
  const [selectedVersion, setSelectedVersion] = useState<string | null>(null)
  const [rollbackError, setRollbackError] = useState<string | null>(null)
  const [scriptApproved, setScriptApproved] = useState(false)
  const [unpublished, setUnpublished] = useState<BlueprintRollbackResponse | null>(null)
  const [askedInputs, setAskedInputs] = useState<BlueprintInputDefinition[]>([])
  const [inputValues, setInputValues] = useState<Record<string, BlueprintInputValue>>({})
  const decimalGuard = useDecimalGuard()

  const resetAskedInputs = () => {
    setAskedInputs([])
    setInputValues({})
    setRollbackError(null)
  }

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

  const installationsQuery = useQuery({
    queryKey: queryKeys.blueprintInstallations,
    queryFn: ({ signal }) => apiClient.blueprints.listInstallations(signal),
    enabled: open,
  })
  const installations = (installationsQuery.data ?? []).filter(
    (i) => i.repositoryId === installed.repositoryId && i.blueprintId === installed.blueprintSlug,
  )
  const installation = installations.length === 1
    ? installations[0]
    : installations.find((i) => i.id === pickedInstallationId)

  const workflowsQuery = useQuery({
    queryKey: queryKeys.workflows,
    queryFn: ({ signal }) => apiClient.workflows.list(signal),
    enabled: open && installations.length > 1,
  })
  const workflowName = (workflowId: string) => workflowsQuery.data?.find((w) => w.id === workflowId)?.name

  const canRollback = !!installation
    && !!selectedVersion
    && (!showScriptApproval || scriptApproved)
    && (!draftDiscardPromptShown || draftDiscardConfirmed)
    && areBindingsComplete(askedInputs, inputValues)
    && !decimalGuard.blocked

  const rollbackMutation = useMutation({
    mutationFn: (target: { version: string; installationId: string; inputBindings?: Record<string, BlueprintInputValue> }) =>
      apiClient.blueprints.rollbackMarketplaceBlueprint(
        installed.repositoryId,
        installed.blueprintSlug,
        target,
        showScriptApproval && scriptApproved ? true : undefined,
        draftDiscardPromptShown && draftDiscardConfirmed ? true : undefined,
      ),
    onSuccess: (res) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintMarketplace() })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintInstallations })
      void queryClient.invalidateQueries({
        queryKey: queryKeys.blueprintDetails(installed.repositoryId, installed.blueprintSlug),
      })
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      if ((res.outcome === 'Published' || res.outcome === 'Unchanged') && res.droppedSecrets.length === 0) onRolledBack(res.toVersion)
      else setUnpublished(res)
    },
    onError: (err: unknown) => {
      const asked = rollbackInputsAsked(err)
      if (asked && installation) {
        const names = new Set(asked.map((input) => input.name))
        const inputs = [...askedInputs.filter((input) => !names.has(input.name)), ...asked]
        const stored = parseBindings(installation.inputBindingsJson)
        setAskedInputs(inputs)
        setInputValues({
          ...stored,
          ...initialBindings(inputs, stored),
          ...inputValues,
        })
      }
      if (draftDiscardAsked(err)) {
        setDraftDiscardPromptShown(true)
        setRollbackError(null)
        return
      }
      const msg = err instanceof Error ? err.message : 'Rollback failed'
      setRollbackError(msg)
    },
  })

  const priorVersions = (versionsQuery.data ?? [])
    .filter((v) => v.isInstalled && v.version !== installation?.installedVersion && !v.isSoftDeleted)
    .sort((a, b) => {
      if (!a.installedAtUtc && !b.installedAtUtc) return 0
      if (!a.installedAtUtc) return 1
      if (!b.installedAtUtc) return -1
      return b.installedAtUtc.localeCompare(a.installedAtUtc)
    })
    .filter((v, index, sorted) => sorted.findIndex((other) => other.version === v.version) === index)

  const askedNames = new Set(askedInputs.map((input) => input.name))
  const rollback = () => {
    if (!installation || !selectedVersion) return
    rollbackMutation.mutate({
      version: selectedVersion,
      installationId: installation.id,
      ...(askedInputs.length > 0 && {
        inputBindings: Object.fromEntries(Object.entries(inputValues).filter(([name]) => askedNames.has(name))),
      }),
    })
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Rollback: {installed.blueprintName}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {installations.length > 1 && (
            <>
              <Typography variant="subtitle2">Select the installation to roll back:</Typography>
              <List dense disablePadding>
                {installations.map((i) => (
                  <ListItemButton
                    key={i.id}
                    selected={pickedInstallationId === i.id}
                    onClick={() => {
                      setPickedInstallationId(i.id)
                      setSelectedVersion(null)
                      resetAskedInputs()
                      setDraftDiscardPromptShown(false)
                      setDraftDiscardConfirmed(false)
                    }}
                  >
                    <ListItemText
                      primary={workflowName(i.workflowId) ?? 'Installation'}
                      secondary={
                        <>
                          <span>Version {i.installedVersion}</span> · Installed: <Timestamp value={i.installedUtc} />
                        </>
                      }
                    />
                  </ListItemButton>
                ))}
              </List>
            </>
          )}
          {installation && (
            <Typography variant="body2" color="textSecondary">
              Current version: <strong>{installation.installedVersion}</strong>
            </Typography>
          )}
          <Alert severity="warning">
            Rolling back rewrites the installed workflow from the selected version and overwrites any changes made to
            it by hand.
          </Alert>
          {installationsQuery.isError && (
            <Alert severity="error">Failed to load installations</Alert>
          )}
          {versionsQuery.isLoading && <CircularProgress size={24} />}
          {versionsQuery.isError && (
            <Alert severity="error">Failed to load version history</Alert>
          )}
          {installation && !versionsQuery.isLoading && priorVersions.length === 0 && (
            <Typography variant="body2" color="textSecondary">
              No prior versions available for rollback.
            </Typography>
          )}
          {installation && priorVersions.length > 0 && (
            <>
              <Typography variant="subtitle2">Select target version:</Typography>
              <List dense disablePadding>
                {priorVersions.map((v) => (
                  <ListItemButton
                    key={v.version}
                    selected={selectedVersion === v.version}
                    onClick={() => {
                      setSelectedVersion(v.version)
                      resetAskedInputs()
                    }}
                  >
                    <ListItemText
                      primary={v.version}
                      secondary={
                        v.installedAtUtc
                          ? <>Installed: <Timestamp value={v.installedAtUtc} /></>
                          : undefined
                      }
                    />
                  </ListItemButton>
                ))}
              </List>
            </>
          )}
          {askedInputs.length > 0 && (
            <>
              <Typography variant="subtitle2">Version {selectedVersion} needs these input values:</Typography>
              <DecimalGuardContext value={decimalGuard.registry}>
                <BlueprintInputForm inputs={askedInputs} values={inputValues} onChange={setInputValues} />
              </DecimalGuardContext>
            </>
          )}
          {showScriptApproval && (
            <ScriptApprovalCheckbox checked={scriptApproved} onChange={setScriptApproved} />
          )}
          {draftDiscardPromptShown && (
            <DraftDiscardConfirm action="rollback" checked={draftDiscardConfirmed} onChange={setDraftDiscardConfirmed} />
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
    </Dialog>
  )
}
