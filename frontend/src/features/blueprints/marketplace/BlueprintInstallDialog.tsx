import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import type { BlueprintInputDefinition, BlueprintInputValue, InstallBlueprintResponse } from '../../../contracts/blueprintContracts'
import type { BlueprintMarketplaceDetail } from '../../../contracts/generated/blueprints'
import { BlueprintInputForm } from '../BlueprintInputForm'
import { areBindingsComplete, initialBindings, scriptApprovalAsked } from '../blueprintInputUtils'
import { ScriptApprovalAskedNotice, ScriptApprovalCheckbox } from '../ScriptApprovalCheckbox'
import { WorkflowSaveAnswerSummary } from '../../automations/WorkflowSaveAnswerSummary'
import { DroppedSecretsNotice } from '../../automations/DroppedSecretsNotice'
import { useYankedConfirm } from '../../ui/useYankedConfirm'

interface Props {
  open: boolean
  detail: BlueprintMarketplaceDetail
  onClose: () => void
  onInstalled: (workflowId: string, workflowName: string) => void
}

function parseInputsSchema(json?: string | null) {
  if (!json) return []
  try {
    const parsed = JSON.parse(json) as unknown
    if (Array.isArray(parsed)) return parsed
    return []
  } catch {
    return []
  }
}

export function BlueprintInstallDialog({ open, detail, onClose, onInstalled }: Props) {
  const queryClient = useQueryClient()
  const inputDefs = parseInputsSchema(detail.inputsSchemaJson)
  const [bindings, setBindings] = useState<Record<string, BlueprintInputValue>>(() =>
    initialBindings(inputDefs as BlueprintInputDefinition[]),
  )
  const [submitError, setSubmitError] = useState<string | null>(null)
  const [unpublished, setUnpublished] = useState<InstallBlueprintResponse | null>(null)
  const [askedScriptNodes, setAskedScriptNodes] = useState<string[] | null>(null)
  const [scriptApproved, setScriptApproved] = useState(false)

  const installMutation = useMutation({
    mutationFn: () =>
      apiClient.blueprints.installMarketplaceBlueprint(
        detail.repositoryId,
        detail.blueprintSlug,
        {
          version: detail.version,
          inputBindings: bindings,
          approveScripts: askedScriptNodes !== null && scriptApproved ? true : undefined,
        },
      ),
    onSuccess: (res) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintMarketplace() })
      if ((res.outcome === 'Published' || res.outcome === 'Unchanged') && res.droppedSecrets.length === 0) onInstalled(res.workflowId, res.workflowName)
      else setUnpublished(res)
    },
    onError: (err: unknown) => {
      const asked = scriptApprovalAsked(err)
      if (asked) {
        setAskedScriptNodes(asked)
        return
      }
      const msg = err instanceof Error ? err.message : 'Install failed'
      setSubmitError(msg)
    },
  })

  const decimalGuard = useDecimalGuard()
  const isComplete = (inputDefs.length === 0 || areBindingsComplete(inputDefs as never[], bindings)) && !decimalGuard.blocked
    && (askedScriptNodes === null || scriptApproved)

  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()

  function handleInstall() {
    confirmIfYanked(detail.yanked, detail.version, () => {
      setSubmitError(null)
      installMutation.mutate()
    })
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Install: {detail.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="textSecondary">
            Version {detail.version}{detail.author ? ` by ${detail.author}` : ''}
          </Typography>
          {inputDefs.length > 0 && (
            <Box>
              <Typography variant="subtitle2" gutterBottom>
                Configure inputs
              </Typography>
              <DecimalGuardContext value={decimalGuard.registry}>
                <BlueprintInputForm
                  inputs={inputDefs as never[]}
                  values={bindings}
                  onChange={setBindings}
                />
              </DecimalGuardContext>
            </Box>
          )}
          {askedScriptNodes && (
            <>
              <ScriptApprovalAskedNotice nodeIds={askedScriptNodes} />
              <ScriptApprovalCheckbox checked={scriptApproved} onChange={setScriptApproved} />
            </>
          )}
          {submitError && <Alert severity="error">{submitError}</Alert>}
          {unpublished && (unpublished.outcome === 'Published' || unpublished.outcome === 'Unchanged' ? (
            <Alert severity="success">Installed as &quot;{unpublished.workflowName}&quot;.</Alert>
          ) : (
            <WorkflowSaveAnswerSummary
              title={`Installed as "${unpublished.workflowName}", not running yet`}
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
          <Button variant="contained" onClick={() => onInstalled(unpublished.workflowId, unpublished.workflowName)}>
            Done
          </Button>
        ) : (
        <>
        <Button onClick={onClose} disabled={installMutation.isPending}>
          Cancel
        </Button>
        <Button
          variant="contained"
          onClick={handleInstall}
          disabled={!isComplete || installMutation.isPending}
          startIcon={installMutation.isPending ? <CircularProgress size={16} /> : null}
        >
          Install
        </Button>
        </>
        )}
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
