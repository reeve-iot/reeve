import { useMemo, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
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
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { BlueprintInputDefinition, BlueprintInputValue } from '../../contracts/blueprintContracts'
import { BlueprintInputForm } from './BlueprintInputForm'
import { areBindingsComplete, draftDiscardAsked, initialBindings, needsScriptApproval, scriptApprovalAsked } from './blueprintInputUtils'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { ScriptApprovalAskedNotice, ScriptApprovalCheckbox } from './ScriptApprovalCheckbox'
import { DraftDiscardConfirm } from './DraftDiscardConfirm'
import { useYankedConfirm } from '../ui/useYankedConfirm'

interface Props {
  installationId: string
  repoId: string
  blueprintId: string
  onClose: () => void
  onRepaired: () => void
}

function parseSchema(json?: string | null): BlueprintInputDefinition[] {
  if (!json) return []
  try {
    const parsed = JSON.parse(json) as unknown
    return Array.isArray(parsed) ? (parsed as BlueprintInputDefinition[]) : []
  } catch {
    return []
  }
}

function parseBindings(json: string): Record<string, BlueprintInputValue> {
  try {
    const parsed = JSON.parse(json) as unknown
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return parsed as Record<string, BlueprintInputValue>
    }
  } catch {
  }
  return {}
}

export function RepairBlueprintDialog({
  installationId,
  repoId,
  blueprintId,
  onClose,
  onRepaired,
}: Props) {
  const installationQuery = useQuery({
    queryKey: queryKeys.blueprintInstallation(installationId),
    queryFn: ({ signal }) => apiClient.blueprints.getInstallation(installationId, signal),
  })

  const detailsQuery = useQuery({
    queryKey: queryKeys.blueprintDetails(repoId, blueprintId),
    queryFn: ({ signal }) => apiClient.blueprints.getBlueprintDetails(repoId, blueprintId, signal),
  })

  const errorsQuery = useQuery({
    queryKey: queryKeys.blueprintBindingErrors(installationId),
    queryFn: ({ signal }) => apiClient.blueprints.getBindingErrors(installationId, signal),
  })

  const inputs = useMemo(
    () => parseSchema(detailsQuery.data?.inputsSchemaJson),
    [detailsQuery.data?.inputsSchemaJson],
  )

  const currentBindings = useMemo(
    () => (installationQuery.data ? parseBindings(installationQuery.data.inputBindingsJson) : {}),
    [installationQuery.data],
  )

  const [bindings, setBindings] = useState<Record<string, BlueprintInputValue>>({})
  const [initialised, setInitialised] = useState(false)
  const [scriptApproved, setScriptApproved] = useState(false)
  const [askedScriptNodes, setAskedScriptNodes] = useState<string[] | null>(null)
  const [draftDiscardPromptShown, setDraftDiscardPromptShown] = useState(false)
  const [draftDiscardConfirmed, setDraftDiscardConfirmed] = useState(false)

  if (!initialised && installationQuery.data && (detailsQuery.data || detailsQuery.isError)) {
    setBindings(inputs.length > 0 ? initialBindings(inputs, currentBindings) : currentBindings)
    setInitialised(true)
  }

  const errorsByInput = useMemo(() => {
    const out: Record<string, string> = {}
    for (const e of errorsQuery.data ?? []) {
      out[e.inputName] = e.detail ?? e.errorCode
    }
    return out
  }, [errorsQuery.data])

  const highlight = useMemo(
    () => new Set((errorsQuery.data ?? []).map((e) => e.inputName)),
    [errorsQuery.data],
  )

  const showScriptApproval = needsScriptApproval(
    detailsQuery.data?.trustLevel,
    detailsQuery.data?.hasCSharpScriptNodes,
  ) || askedScriptNodes !== null

  const repairMutation = useMutation({
    mutationFn: () =>
      apiClient.blueprints.repairInstallation(
        installationId,
        { inputBindings: bindings },
        showScriptApproval && scriptApproved ? true : undefined,
        draftDiscardPromptShown && draftDiscardConfirmed ? true : undefined,
      ),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintInstallations })
      void queryClient.invalidateQueries({
        queryKey: queryKeys.blueprintInstallation(installationId),
      })
      void queryClient.invalidateQueries({
        queryKey: queryKeys.blueprintBindingErrors(installationId),
      })
      onRepaired()
    },
    onError: (error: unknown) => {
      const asked = scriptApprovalAsked(error)
      if (asked) setAskedScriptNodes(asked)
      if (draftDiscardAsked(error)) setDraftDiscardPromptShown(true)
    },
  })

  const decimalGuard = useDecimalGuard()
  const canSubmit = areBindingsComplete(inputs, bindings) && !decimalGuard.blocked && (!showScriptApproval || scriptApproved)
    && (!draftDiscardPromptShown || draftDiscardConfirmed)
  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()
  const repair = () => {
    const details = detailsQuery.data
    const movesToYanked = Boolean(details?.yanked && installationQuery.data?.installedVersion !== details.version)
    confirmIfYanked(movesToYanked, details?.version ?? '', () => repairMutation.mutate())
  }
  const loading = installationQuery.isLoading || detailsQuery.isLoading || errorsQuery.isLoading

  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Repair blueprint bindings</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          {loading && (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
              <CircularProgress />
            </Box>
          )}
          {!loading && (
            <Stack spacing={2} sx={{ mt: 1 }}>
              <Alert severity="warning">
                {highlight.size === 0
                  ? 'Some bindings no longer resolve. Update them to repair the installation.'
                  : `${highlight.size} binding(s) no longer resolve. The affected inputs are highlighted.`}
              </Alert>
              {detailsQuery.data && (
                <Typography variant="body2" color="textSecondary">
                  {detailsQuery.data.name} v{detailsQuery.data.version}
                </Typography>
              )}
              {detailsQuery.data && installationQuery.data
                && installationQuery.data.installedVersion !== detailsQuery.data.version && (
                <Alert severity="info">
                  Repair moves this installation from v{installationQuery.data.installedVersion} to
                  v{detailsQuery.data.version}, the latest version.
                </Alert>
              )}
              <BlueprintInputForm
                inputs={inputs}
                values={bindings}
                onChange={setBindings}
                errors={errorsByInput}
                highlightInputs={highlight}
              />
              {showScriptApproval && (
                <ScriptApprovalCheckbox checked={scriptApproved} onChange={setScriptApproved} />
              )}
              {askedScriptNodes && <ScriptApprovalAskedNotice nodeIds={askedScriptNodes} />}
              {draftDiscardPromptShown && (
                <DraftDiscardConfirm action="repair" checked={draftDiscardConfirmed} onChange={setDraftDiscardConfirmed} />
              )}
              {repairMutation.isError && !scriptApprovalAsked(repairMutation.error) && !draftDiscardAsked(repairMutation.error) && (
                <Alert severity="error">
                  {(repairMutation.error as Error).message ?? 'Repair failed'}
                </Alert>
              )}
            </Stack>
          )}
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onClose} disabled={repairMutation.isPending}>Cancel</Button>
        <Button
          variant="contained"
          onClick={repair}
          disabled={loading || !canSubmit || repairMutation.isPending}
        >
          {repairMutation.isPending ? 'Repairing…' : 'Repair'}
        </Button>
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
