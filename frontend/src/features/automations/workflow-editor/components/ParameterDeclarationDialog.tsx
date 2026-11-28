import { useEffect } from 'react'
import { FormControl, InputLabel, MenuItem, Select } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import type { PortTypeName, WorkflowParameter } from '@reeve-iot/workflow-core'
import { ParameterDeclarationDialog as LibraryParameterDeclarationDialog } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { ConcurrencySectionValue } from '../ConcurrencySection'
import { CHANNEL_ATOMS, PROPERTY_ARGUMENTS, propertyTerm } from '../../propertyTargets'
import { DEVICE_SUBTYPES, DEVICE_SUBTYPE_COLLECTIONS } from '../../deviceSubtypes'

const REEVE_PARAMETER_TYPES: PortTypeName[] = [
  'String', 'Number', 'Boolean', 'Int', 'DateTime',
  'Device', ...(DEVICE_SUBTYPES as PortTypeName[]), 'Room', 'Scene',
  ...PROPERTY_ARGUMENTS.map(propertyTerm), ...(CHANNEL_ATOMS.map((atom) => atom.name) as PortTypeName[]),
  'Collection<String>', 'Collection<Number>', 'Collection<Device>', ...(DEVICE_SUBTYPE_COLLECTIONS as PortTypeName[]),
]

interface ParameterDeclarationDialogProps {
  isOpen: boolean
  onClose: () => void
  inputParameters: WorkflowParameter[]
  setInputParameters: (params: WorkflowParameter[]) => void
  outputParameters: WorkflowParameter[]
  setOutputParameters: (params: WorkflowParameter[]) => void
  name: string
  setName: (name: string) => void
  description: string | null
  setDescription: (desc: string | null) => void
  folderId: string | null
  setFolderId: (id: string | null) => void
  concurrency: ConcurrencySectionValue
  setConcurrency: (next: ConcurrencySectionValue) => void
  executionTimeoutSeconds?: number | null
  setExecutionTimeoutSeconds?: (next: number | null) => void
  retryPolicyJson?: string | null
  setRetryPolicyJson?: (next: string | null) => void
  checkpointPolicyJson?: string | null
  setCheckpointPolicyJson?: (next: string | null) => void
}

function FolderPicker({ folderId, setFolderId }: Pick<ParameterDeclarationDialogProps, 'folderId' | 'setFolderId'>) {
  const foldersQuery = useQuery({
    queryKey: queryKeys.automationFolders,
    queryFn: ({ signal }) => apiClient.automationFolders.list(signal),
  })
  const folders = foldersQuery.data ?? []
  const isDangling = foldersQuery.isSuccess && folderId !== null && !folders.some((f) => f.id === folderId)
  useEffect(() => { if (isDangling) setFolderId(null) }, [isDangling, setFolderId])
  return (
    <FormControl fullWidth>
      <InputLabel id="workflow-folder-label">Folder</InputLabel>
      <Select
        labelId="workflow-folder-label" label="Folder"
        value={isDangling ? '' : folderId ?? ''} onChange={(e) => { setFolderId(e.target.value || null) }}
      >
        <MenuItem value=""><em>None</em></MenuItem>
        {folders.map((f) => <MenuItem key={f.id} value={f.id}>{f.name}</MenuItem>)}
      </Select>
    </FormControl>
  )
}

export const ParameterDeclarationDialog = ({
  isOpen, onClose, inputParameters, setInputParameters, outputParameters, setOutputParameters,
  name, setName, description, setDescription, folderId, setFolderId, concurrency, setConcurrency,
  executionTimeoutSeconds, setExecutionTimeoutSeconds, retryPolicyJson, setRetryPolicyJson,
  checkpointPolicyJson, setCheckpointPolicyJson,
}: ParameterDeclarationDialogProps) => (
  <EditorStoreBridge>
    <LibraryParameterDeclarationDialog
      open={isOpen} onClose={onClose}
      inputParameters={inputParameters} onInputParametersChange={setInputParameters}
      outputParameters={outputParameters} onOutputParametersChange={setOutputParameters}
      name={name} onNameChange={setName}
      description={description} onDescriptionChange={setDescription}
      concurrency={concurrency} onConcurrencyChange={setConcurrency}
      {...(setExecutionTimeoutSeconds && { executionTimeoutSeconds, onExecutionTimeoutSecondsChange: setExecutionTimeoutSeconds })}
      {...(setRetryPolicyJson && { retryPolicyJson, onRetryPolicyJsonChange: setRetryPolicyJson })}
      {...(setCheckpointPolicyJson && { checkpointPolicyJson, onCheckpointPolicyJsonChange: setCheckpointPolicyJson })}
      parameterTypes={REEVE_PARAMETER_TYPES}
      generalSlot={<FolderPicker folderId={folderId} setFolderId={setFolderId} />}
    />
  </EditorStoreBridge>
)
