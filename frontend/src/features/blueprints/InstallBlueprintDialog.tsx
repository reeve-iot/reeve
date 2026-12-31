import { useMemo, useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type {
  BlueprintInputDefinition,
  BlueprintInputValue,
  BlueprintTrustLevel,
  InstallBlueprintResponse,
} from '../../contracts/blueprintContracts'
import type { InstallBlueprintWithInputsRequest } from '../../contracts/generated/blueprints'
import { BlueprintInputForm } from './BlueprintInputForm'
import { ScriptApprovalAskedNotice, ScriptApprovalCheckbox } from './ScriptApprovalCheckbox'
import { areBindingsComplete, initialBindings, needsScriptApproval, scriptApprovalAsked } from './blueprintInputUtils'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { WorkflowSaveAnswerSummary } from '../automations/WorkflowSaveAnswerSummary'
import { DroppedSecretsNotice } from '../automations/DroppedSecretsNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { findingEditorRoute } from '../alerts/findingLinks'
import { useYankedConfirm } from '../ui/useYankedConfirm'

interface Props {
  repoId: string
  blueprintId: string
  blueprintName: string
  blueprintVersion: string
  yanked?: boolean
  hasCSharpScriptNodes: boolean
  holdsCSharpScript: boolean
  trustLevel: BlueprintTrustLevel
  inputsSchemaJson?: string | null
  initialBindings?: Record<string, BlueprintInputValue>
  folders: { id: string; name: string }[]
  onClose: () => void
  onInstalled: () => void
}

function parseInputsSchema(json?: string | null): BlueprintInputDefinition[] {
  if (!json) return []
  try {
    const parsed = JSON.parse(json) as unknown
    if (Array.isArray(parsed)) return parsed as BlueprintInputDefinition[]
    return []
  } catch {
    return []
  }
}

export function InstallBlueprintDialog({
  repoId,
  blueprintId,
  blueprintName,
  blueprintVersion,
  yanked = false,
  hasCSharpScriptNodes,
  holdsCSharpScript,
  trustLevel,
  inputsSchemaJson,
  initialBindings: initialBindingsProp,
  folders,
  onClose,
  onInstalled,
}: Props) {
  const navigate = useNavigate()
  const inputs = useMemo(() => parseInputsSchema(inputsSchemaJson), [inputsSchemaJson])

  const [newName, setNewName] = useState(blueprintName)
  const [folderId, setFolderId] = useState('')
  const [bindings, setBindings] = useState<Record<string, BlueprintInputValue>>(() =>
    initialBindings(inputs, initialBindingsProp),
  )
  const [scriptApproved, setScriptApproved] = useState(false)
  const [installed, setInstalled] = useState<InstallBlueprintResponse | null>(null)
  const [askedScriptNodes, setAskedScriptNodes] = useState<string[] | null>(null)

  const showScriptWarning = needsScriptApproval(trustLevel, hasCSharpScriptNodes) || askedScriptNodes !== null
  const scriptingEnabled = useIsCapabilityOn('cSharpScripting')
  const scriptingSwitchedOff = holdsCSharpScript && !scriptingEnabled

  const installMutation = useMutation({
    mutationFn: () => {
      const req: InstallBlueprintWithInputsRequest = {
        version: blueprintVersion,
        inputBindings: bindings,
        newName: newName || undefined,
        folderId: folderId || undefined,
        approveScripts: showScriptWarning && scriptApproved ? true : undefined,
      }
      return apiClient.blueprints.installBlueprintWithInputs(repoId, blueprintId, req)
    },
    onSuccess: (res) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprints() })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintInstallations })
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      setInstalled(res)
    },
    onError: (error: unknown) => {
      const asked = scriptApprovalAsked(error)
      if (asked) setAskedScriptNodes(asked)
    },
  })

  const decimalGuard = useDecimalGuard()
  const requiredInputsBound = areBindingsComplete(inputs, bindings)
  const canInstall = (!showScriptWarning || scriptApproved) && requiredInputsBound && !decimalGuard.blocked && !scriptingSwitchedOff

  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()

  if (installed) {
    return (
      <Dialog open onClose={onInstalled} maxWidth="xs" fullWidth>
        <DialogTitle>Blueprint installed</DialogTitle>
        <DialogContent>
          {installed.outcome === 'Published' || installed.outcome === 'Unchanged' ? (
            <Alert severity="success" sx={{ mb: 2 }}>
              Blueprint installed successfully as &quot;{installed.workflowName}&quot;.
            </Alert>
          ) : (
            <Box sx={{ mb: 2 }}>
              <WorkflowSaveAnswerSummary
                title={`Installed as "${installed.workflowName}", not running yet`}
                outcome={installed.outcome}
                versionNumber={installed.versionNumber}
                diagnostics={installed.diagnostics}
                workflowId={installed.workflowId}
              />
            </Box>
          )}
          {installed.droppedSecrets.length > 0 && (
            <Box sx={{ mb: 2 }}>
              <DroppedSecretsNotice drops={installed.droppedSecrets} workflowId={installed.workflowId} />
            </Box>
          )}
          <Button
            variant="outlined"
            fullWidth
            onClick={() => {
              void navigate(findingEditorRoute({ objectType: 'workflow', objectId: installed.workflowId }))
              onInstalled()
            }}
          >
            Go to workflow
          </Button>
        </DialogContent>
        <DialogActions>
          <Button onClick={onInstalled}>Close</Button>
        </DialogActions>
      </Dialog>
    )
  }

  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Install blueprint</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {scriptingSwitchedOff && (
              <Alert severity="error">
                This blueprint contains C# script nodes, and the deployment turned C# scripting off, so it cannot be installed.
              </Alert>
            )}
            {showScriptWarning && (
              <Alert severity="warning">
                This blueprint contains custom C# script nodes. Review carefully before installing.
              </Alert>
            )}

            <TextField
              label="Workflow name"
              fullWidth
              value={newName}
              onChange={(e) => setNewName(e.target.value)}
            />

            <FormControl fullWidth>
              <InputLabel>Folder</InputLabel>
              <Select
                value={folderId}
                label="Folder"
                onChange={(e) => setFolderId(e.target.value)}
              >
                <MenuItem value="">
                  <em>None</em>
                </MenuItem>
                {folders.map((f) => (
                  <MenuItem key={f.id} value={f.id}>
                    {f.name}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>

            {inputs.length > 0 && (
              <>
                <Divider />
                <Typography variant="subtitle2">Inputs</Typography>
                <BlueprintInputForm
                  inputs={inputs}
                  values={bindings}
                  onChange={setBindings}
                />
              </>
            )}

            {askedScriptNodes && <ScriptApprovalAskedNotice nodeIds={askedScriptNodes} />}

            {showScriptWarning && (
              <ScriptApprovalCheckbox checked={scriptApproved} onChange={setScriptApproved} />
            )}

            {installMutation.isError && !scriptApprovalAsked(installMutation.error) && (
              <Alert severity="error">
                {(installMutation.error as Error).message ?? 'Installation failed'}
              </Alert>
            )}
          </Stack>
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onClose} disabled={installMutation.isPending}>Cancel</Button>
        <Button
          variant="contained"
          onClick={() => confirmIfYanked({ yanked, version: blueprintVersion }, () => installMutation.mutate())}
          disabled={!canInstall || installMutation.isPending}
        >
          {installMutation.isPending ? 'Installing…' : 'Install'}
        </Button>
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
