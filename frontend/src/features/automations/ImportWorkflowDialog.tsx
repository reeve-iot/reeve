import { useState, useRef } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  TextField,
  Stack,
  Alert,
  Typography,
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  Divider,
  Chip,
  Box,
  CircularProgress,
  Paper,
} from '@mui/material'
import UploadFileIcon from '@mui/icons-material/UploadFile'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { type WorkflowExport, workflowExportSchema } from '../../contracts/automationContracts'
import type {
  BundleImportValidationResult,
  CompilationDiagnosticResponse,
  DroppedWorkflowSecretResponse,
  WorkflowImportValidationResult,
  WorkflowSaveOutcome,
} from '../../contracts/generated/automations'
import { readWorkflowSaveRefusal } from './workflowSaveAnswer'
import { CompilationDiagnosticList, WorkflowSaveAnswerSummary } from './WorkflowSaveAnswerSummary'
import { DroppedSecretsNotice } from './DroppedSecretsNotice'
import { readStoredBlocks } from './workflow-editor/utils/storedBlocks'

type Step = 'input' | 'mapping' | 'bundle-mapping' | 'result' | 'done'

function ImportRefusal({ error, fallback, definitionJson }: { error: unknown; fallback: string; definitionJson?: string }) {
  const refusal = readWorkflowSaveRefusal(error)
  return (
    <Alert severity="error">
      {refusal.detail || fallback}
      {refusal.kind === 'doesNotCompile' && (
        <CompilationDiagnosticList diagnostics={refusal.diagnostics} blocks={readStoredBlocks(definitionJson)} />
      )}
    </Alert>
  )
}

interface ImportedAnswers {
  openWorkflowId: string
  notice: string | null
  entries: { key: string; title: string; outcome: WorkflowSaveOutcome; versionNumber: number | null; diagnostics: CompilationDiagnosticResponse[]; droppedSecrets: DroppedWorkflowSecretResponse[] }[]
}
type FileType = 'json' | 'zip'

interface Props {
  open: boolean
  onClose: () => void
  onImported: (workflowId: string) => void
  folders: { id: string; name: string }[]
}

export function ImportWorkflowDialog({ open, onClose, onImported, folders }: Props) {
  const [step, setStep] = useState<Step>('input')
  const [fileType, setFileType] = useState<FileType>('json')
  const [file, setFile] = useState<File | null>(null)
  const [rawJson, setRawJson] = useState('')
  const [parseError, setParseError] = useState<string | null>(null)
  const [parsedDto, setParsedDto] = useState<WorkflowExport | null>(null)
  const [validation, setValidation] = useState<WorkflowImportValidationResult | null>(null)
  const [bundleValidation, setBundleValidation] = useState<BundleImportValidationResult | null>(null)
  const [deviceMapping, setDeviceMapping] = useState<Record<string, string>>({})
  const [roomMapping, setRoomMapping] = useState<Record<string, string>>({})
  const [overrideName, setOverrideName] = useState('')
  const [selectedFolderId, setSelectedFolderId] = useState('')
  const [importedAnswers, setImportedAnswers] = useState<ImportedAnswers | null>(null)

  const fileInputRef = useRef<HTMLInputElement>(null)

  const roomsQuery = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
    enabled: step === 'mapping' || step === 'bundle-mapping',
  })

  const devicesQuery = useQuery({
    queryKey: queryKeys.logicalDevices.list({ pageSize: 500 }),
    queryFn: () => apiClient.logicalDevices.list({ pageSize: 500 }),
    enabled: step === 'mapping' || step === 'bundle-mapping',
  })

  const validateMutation = useMutation({
    mutationFn: (dto: WorkflowExport) => apiClient.workflows.validateImport(dto),
    onSuccess: (result) => {
      setValidation(result)
      setStep('mapping')
    },
  })

  const validateBundleMutation = useMutation({
    mutationFn: (f: File) => apiClient.workflows.validateBundle(f),
    onSuccess: (result) => {
      setBundleValidation(result)
      setStep('bundle-mapping')
    },
  })

  const importMutation = useMutation({
    mutationFn: () => {
      if (!parsedDto) throw new Error('No workflow definition loaded')
      const filteredDeviceMapping = Object.fromEntries(
        Object.entries(deviceMapping).filter(([, v]) => !!v)
      )
      const filteredRoomMapping = Object.fromEntries(
        Object.entries(roomMapping).filter(([, v]) => !!v)
      )
      return apiClient.workflows.import({
        definition: parsedDto,
        overrideName: overrideName || null,
        folderId: selectedFolderId || null,
        deviceIdMapping: Object.keys(filteredDeviceMapping).length > 0 ? filteredDeviceMapping : null,
        roomIdMapping: Object.keys(filteredRoomMapping).length > 0 ? filteredRoomMapping : null,
      })
    },
    onSuccess: (answer) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      if (answer.outcome === 'Published' && answer.droppedSecrets.length === 0) {
        onImported(answer.workflow.id)
        handleClose()
        return
      }
      setImportedAnswers({
        openWorkflowId: answer.workflow.id,
        notice: null,
        entries: [{ key: answer.workflow.id, title: answer.workflow.name, outcome: answer.outcome, versionNumber: answer.versionNumber, diagnostics: answer.diagnostics, droppedSecrets: answer.droppedSecrets }],
      })
      setStep('result')
    },
    onError: (error) => {
      const refusal = readWorkflowSaveRefusal(error)
      if (refusal.kind !== 'publishOwed') return
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      const { workflow, versionNumber } = refusal.stored
      setImportedAnswers({
        openWorkflowId: workflow.id,
        notice: refusal.detail,
        entries: [{ key: workflow.id, title: workflow.name, outcome: 'PublishDeferred', versionNumber, diagnostics: [], droppedSecrets: refusal.stored.droppedSecrets }],
      })
      setStep('result')
    },
  })

  const importBundleMutation = useMutation({
    mutationFn: () => {
      if (!file || !bundleValidation) throw new Error('No bundle loaded')
      const filteredDeviceMapping = Object.fromEntries(
        Object.entries(deviceMapping).filter(([, v]) => !!v)
      )
      const filteredRoomMapping = Object.fromEntries(
        Object.entries(roomMapping).filter(([, v]) => !!v)
      )
      return apiClient.workflows.importBundle(file, {
        deviceIdMapping: Object.keys(filteredDeviceMapping).length > 0 ? filteredDeviceMapping : null,
        roomIdMapping: Object.keys(filteredRoomMapping).length > 0 ? filteredRoomMapping : null,
        workflowNameOverrides: null,
        sceneNameOverrides: null,
        folderId: selectedFolderId || null,
      })
    },
    onSuccess: (result) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      const firstId = result.workflowIds[0]
      if (firstId !== undefined && result.workflows.some((entry) => entry.outcome !== 'Published' || entry.droppedSecrets.length > 0)) {
        setImportedAnswers({
          openWorkflowId: firstId,
          notice: null,
          entries: result.workflows.map((entry) => ({
            key: entry.workflowId,
            title: entry.workflowName ?? `Workflow ${entry.workflowId}`,
            outcome: entry.outcome,
            versionNumber: entry.versionNumber,
            diagnostics: entry.diagnostics,
            droppedSecrets: entry.droppedSecrets,
          })),
        })
        setStep('result')
        return
      }
      if (firstId !== undefined) {
        onImported(firstId)
      }
      handleClose()
    },
  })

  function handleClose() {
    setStep('input')
    setFileType('json')
    setFile(null)
    setRawJson('')
    setParseError(null)
    setParsedDto(null)
    setValidation(null)
    setBundleValidation(null)
    setDeviceMapping({})
    setRoomMapping({})
    setOverrideName('')
    setSelectedFolderId('')
    setImportedAnswers(null)
    onClose()
  }

  function handleFileChange(e: React.ChangeEvent<HTMLInputElement>) {
    const selectedFile = e.target.files?.[0]
    if (!selectedFile) return

    const isZip = selectedFile.name.endsWith('.zip') || selectedFile.type === 'application/zip'
    setFile(selectedFile)
    setFileType(isZip ? 'zip' : 'json')
    setParseError(null)

    if (!isZip) {
      selectedFile.text().then(setRawJson, () => setParseError('The file could not be read.'))
    } else {
      setRawJson('')
    }

    e.target.value = ''
  }

  function handleValidate() {
    setParseError(null)

    if (fileType === 'zip') {
      if (!file) {
        setParseError('No file selected')
        return
      }
      validateBundleMutation.mutate(file)
      return
    }

    let parsed: unknown
    try {
      parsed = JSON.parse(rawJson)
    } catch {
      setParseError('Invalid JSON – check the pasted content.')
      return
    }

    const result = workflowExportSchema.safeParse(parsed)
    if (!result.success) {
      const issues = result.error.issues.map((i) => `${i.path.join('.')}: ${i.message}`).join('; ')
      setParseError(`Schema validation failed: ${issues}`)
      return
    }

    setParsedDto(result.data)
    setOverrideName(result.data.name)
    validateMutation.mutate(result.data)
  }

  const hasMissingBlocks = (validation?.missingBlockTypeIds.length ?? 0) > 0
  const hasDeviceRefs = (validation?.deviceReferenceIds.length ?? 0) > 0
  const hasRoomRefs = (validation?.roomReferenceIds.length ?? 0) > 0

  const unmappedDevices = hasDeviceRefs
    ? validation!.deviceReferenceIds.filter((id) => !deviceMapping[id])
    : []
  const unmappedRooms = hasRoomRefs
    ? validation!.roomReferenceIds.filter((id) => !roomMapping[id])
    : []
  const hasSkippedRefs = unmappedDevices.length > 0 || unmappedRooms.length > 0

  const canImport = !hasMissingBlocks

  const devices = devicesQuery.data?.items ?? []
  const rooms = roomsQuery.data ?? []

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="sm" fullWidth>
      <DialogTitle>Import workflow</DialogTitle>

      <DialogContent>
        {step === 'input' && (
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Box sx={{ display: 'flex', gap: 1 }}>
              <Button
                variant="outlined"
                startIcon={<UploadFileIcon />}
                onClick={() => fileInputRef.current?.click()}
                size="small"
              >
                {file ? 'Change file' : 'Upload file'}
              </Button>
              <input
                ref={fileInputRef}
                type="file"
                accept=".json,.zip,application/json,application/zip"
                hidden
                onChange={handleFileChange}
              />
              {file && (
                <Typography variant="body2" sx={{ alignSelf: 'center' }}>
                  {file.name}
                </Typography>
              )}
            </Box>

            <TextField
              label="Or paste JSON here"
              multiline
              minRows={6}
              maxRows={14}
              fullWidth
              value={rawJson}
              onChange={(e) => {
                setRawJson(e.target.value)
                setParseError(null)
              }}
              placeholder='{"schemaVersion":"1.0","name":"My Workflow",...}'
            />

            {parseError && <Alert severity="error">{parseError}</Alert>}
            {validateMutation.isError && <ImportRefusal error={validateMutation.error} fallback="Validation failed" definitionJson={parsedDto?.definitionJson} />}
            {validateBundleMutation.isError && (
              <ImportRefusal error={validateBundleMutation.error} fallback="Validation failed" />
            )}
          </Stack>
        )}

        {step === 'mapping' && validation && parsedDto && (
          <Stack spacing={2} sx={{ mt: 1 }}>
            {hasMissingBlocks && (
              <Alert severity="error">
                <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
                  Missing block types – cannot import:
                </Typography>
                <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
                  {validation.missingBlockTypeIds.map((id) => (
                    <Chip key={id} label={id} size="small" color="error" />
                  ))}
                </Box>
              </Alert>
            )}

            {!hasMissingBlocks && !hasDeviceRefs && !hasRoomRefs && (
              <Alert severity="success">
                Validation passed – no environment-specific references found.
              </Alert>
            )}

            {!hasMissingBlocks && hasSkippedRefs && (
              <Alert severity="warning">
                Unmapped references will keep their original IDs and the workflow will be saved with warnings.
                It will <strong>not be runnable</strong> until you edit it and fix the references.
              </Alert>
            )}

            <TextField
              label="Workflow name"
              fullWidth
              value={overrideName}
              onChange={(e) => setOverrideName(e.target.value)}
            />

            <FormControl fullWidth>
              <InputLabel>Folder</InputLabel>
              <Select
                value={selectedFolderId}
                label="Folder"
                onChange={(e) => setSelectedFolderId(e.target.value)}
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

            {hasDeviceRefs && (
              <>
                <Divider />
                <Typography variant="subtitle2">Map devices from exported workflow:</Typography>
                {devicesQuery.isLoading && <CircularProgress size={20} />}
                {validation.deviceReferenceIds.map((exportedId) => (
                  <FormControl key={exportedId} fullWidth size="small">
                    <InputLabel>
                      Exported device <code>{exportedId.slice(0, 8)}…</code>
                    </InputLabel>
                    <Select
                      value={deviceMapping[exportedId] ?? ''}
                      label={`Exported device ${exportedId.slice(0, 8)}…`}
                      onChange={(e) =>
                        setDeviceMapping((m) => ({ ...m, [exportedId]: e.target.value }))
                      }
                    >
                      <MenuItem value="">
                        <em>Skip (keep original ID)</em>
                      </MenuItem>
                      {devices.map((d) => (
                        <MenuItem key={d.id} value={d.id}>
                          {d.friendlyName}
                        </MenuItem>
                      ))}
                    </Select>
                  </FormControl>
                ))}
              </>
            )}

            {hasRoomRefs && (
              <>
                <Divider />
                <Typography variant="subtitle2">Map rooms from exported workflow:</Typography>
                {roomsQuery.isLoading && <CircularProgress size={20} />}
                {validation.roomReferenceIds.map((exportedId) => (
                  <FormControl key={exportedId} fullWidth size="small">
                    <InputLabel>
                      Exported room <code>{exportedId.slice(0, 8)}…</code>
                    </InputLabel>
                    <Select
                      value={roomMapping[exportedId] ?? ''}
                      label={`Exported room ${exportedId.slice(0, 8)}…`}
                      onChange={(e) =>
                        setRoomMapping((m) => ({ ...m, [exportedId]: e.target.value }))
                      }
                    >
                      <MenuItem value="">
                        <em>Skip (keep original ID)</em>
                      </MenuItem>
                      {rooms.map((r) => (
                        <MenuItem key={r.id} value={r.id}>
                          {r.name}
                        </MenuItem>
                      ))}
                    </Select>
                  </FormControl>
                ))}
              </>
            )}

            {importMutation.isError && step === 'mapping' && (
              <ImportRefusal error={importMutation.error} fallback="Import failed" definitionJson={parsedDto?.definitionJson} />
            )}
          </Stack>
        )}

        {step === 'bundle-mapping' && bundleValidation && (
          <Stack spacing={2} sx={{ mt: 1 }}>
            {bundleValidation.missingBlockTypeIds.length > 0 && (
              <Alert severity="error">
                <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
                  Missing block types – cannot import:
                </Typography>
                <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
                  {bundleValidation.missingBlockTypeIds.map((id) => (
                    <Chip key={id} label={id} size="small" color="error" />
                  ))}
                </Box>
              </Alert>
            )}

            {bundleValidation.missingSceneIds.length > 0 && (
              <Alert severity="warning">
                <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
                  Missing scenes (will be skipped):
                </Typography>
                <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
                  {bundleValidation.missingSceneIds.map((id) => (
                    <Chip key={id} label={id} size="small" />
                  ))}
                </Box>
              </Alert>
            )}

            <Paper sx={{ p: 2 }}>
              <Typography variant="subtitle2" sx={{ mb: 1 }}>
                Bundle contents:
              </Typography>
              <Stack spacing={1}>
                <Box>
                  <Typography variant="body2">
                    <strong>Workflows:</strong> {bundleValidation.workflowValidations ? Object.keys(bundleValidation.workflowValidations).length : 0}
                  </Typography>
                </Box>
                {bundleValidation.missingSceneIds && bundleValidation.missingSceneIds.length > 0 && (
                  <Box>
                    <Typography variant="body2">
                      <strong>Missing scenes (skipped):</strong> {bundleValidation.missingSceneIds.length}
                    </Typography>
                  </Box>
                )}
              </Stack>
            </Paper>

            <FormControl fullWidth>
              <InputLabel>Folder</InputLabel>
              <Select
                value={selectedFolderId}
                label="Folder"
                onChange={(e) => setSelectedFolderId(e.target.value)}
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

            {bundleValidation.deviceReferenceIds.length > 0 && (
              <>
                <Divider />
                <Typography variant="subtitle2">Map devices:</Typography>
                {devicesQuery.isLoading && <CircularProgress size={20} />}
                {bundleValidation.deviceReferenceIds.map((exportedId) => (
                  <FormControl key={exportedId} fullWidth size="small">
                    <InputLabel>
                      Device <code>{exportedId.slice(0, 8)}…</code>
                    </InputLabel>
                    <Select
                      value={deviceMapping[exportedId] ?? ''}
                      label={`Device ${exportedId.slice(0, 8)}…`}
                      onChange={(e) =>
                        setDeviceMapping((m) => ({ ...m, [exportedId]: e.target.value }))
                      }
                    >
                      <MenuItem value="">
                        <em>Skip (keep original ID)</em>
                      </MenuItem>
                      {devices.map((d) => (
                        <MenuItem key={d.id} value={d.id}>
                          {d.friendlyName}
                        </MenuItem>
                      ))}
                    </Select>
                  </FormControl>
                ))}
              </>
            )}

            {bundleValidation.roomReferenceIds.length > 0 && (
              <>
                <Divider />
                <Typography variant="subtitle2">Map rooms:</Typography>
                {roomsQuery.isLoading && <CircularProgress size={20} />}
                {bundleValidation.roomReferenceIds.map((exportedId) => (
                  <FormControl key={exportedId} fullWidth size="small">
                    <InputLabel>
                      Room <code>{exportedId.slice(0, 8)}…</code>
                    </InputLabel>
                    <Select
                      value={roomMapping[exportedId] ?? ''}
                      label={`Room ${exportedId.slice(0, 8)}…`}
                      onChange={(e) =>
                        setRoomMapping((m) => ({ ...m, [exportedId]: e.target.value }))
                      }
                    >
                      <MenuItem value="">
                        <em>Skip (keep original ID)</em>
                      </MenuItem>
                      {rooms.map((r) => (
                        <MenuItem key={r.id} value={r.id}>
                          {r.name}
                        </MenuItem>
                      ))}
                    </Select>
                  </FormControl>
                ))}
              </>
            )}

            {importBundleMutation.isError && (
              <ImportRefusal error={importBundleMutation.error} fallback="Import failed" />
            )}
          </Stack>
        )}
        {step === 'result' && importedAnswers && (
          <Stack spacing={2} data-testid="import-result">
            <Typography variant="body2">
              {importedAnswers.entries.some((entry) => entry.outcome !== 'Published')
                ? 'Imported. Not every workflow was published: automations do not run a draft.'
                : 'Imported and published.'}
            </Typography>
            {importedAnswers.notice && <Alert severity="warning">{importedAnswers.notice}</Alert>}
            {importedAnswers.entries.map((entry) => (
              <Stack key={entry.key} spacing={1}>
                <WorkflowSaveAnswerSummary
                  title={entry.title}
                  outcome={entry.outcome}
                  versionNumber={entry.versionNumber}
                  diagnostics={entry.diagnostics}
                  workflowId={entry.key}
                />
                <DroppedSecretsNotice drops={entry.droppedSecrets} workflowId={entry.key} workflowName={importedAnswers.entries.length > 1 ? entry.title : null} />
              </Stack>
            ))}
          </Stack>
        )}
      </DialogContent>

      <DialogActions>
        {step === 'result' && importedAnswers && (
          <>
            <Button onClick={handleClose}>Close</Button>
            <Button
              variant="contained"
              onClick={() => {
                onImported(importedAnswers.openWorkflowId)
                handleClose()
              }}
            >
              Open in editor
            </Button>
          </>
        )}

        {step === 'input' && (
          <>
            <Button onClick={handleClose}>Cancel</Button>
            <Button
              variant="contained"
              onClick={handleValidate}
              disabled={(!rawJson.trim() && !file) || validateMutation.isPending || validateBundleMutation.isPending}
            >
              {validateMutation.isPending || validateBundleMutation.isPending ? 'Validating…' : 'Next'}
            </Button>
          </>
        )}

        {step === 'mapping' && (
          <>
            <Button onClick={() => setStep('input')}>Back</Button>
            <Button onClick={handleClose}>Cancel</Button>
            <Button
              variant="contained"
              disabled={!canImport || importMutation.isPending}
              onClick={() => importMutation.mutate()}
            >
              {importMutation.isPending ? 'Importing…' : 'Import'}
            </Button>
          </>
        )}

        {step === 'bundle-mapping' && (
          <>
            <Button onClick={() => setStep('input')}>Back</Button>
            <Button onClick={handleClose}>Cancel</Button>
            <Button
              variant="contained"
              disabled={(bundleValidation?.missingBlockTypeIds.length ?? 0) > 0 || importBundleMutation.isPending}
              onClick={() => importBundleMutation.mutate()}
            >
              {importBundleMutation.isPending ? 'Importing…' : 'Import bundle'}
            </Button>
          </>
        )}
      </DialogActions>
    </Dialog>
  )
}
