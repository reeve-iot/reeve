import { useMemo, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import UpdateIcon from '@mui/icons-material/SystemUpdateAlt'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { InstallBlueprintDialog } from './InstallBlueprintDialog'
import { contentHoldsScriptBlock, draftDiscardAsked, needsScriptApproval, scriptApprovalAsked } from './blueprintInputUtils'
import { ScriptApprovalAskedNotice, ScriptApprovalCheckbox } from './ScriptApprovalCheckbox'
import { DraftDiscardConfirm } from './DraftDiscardConfirm'
import { repositoryTrustColor, repositoryTrustLabel } from '../../components/repositoryTrust'
import { useYankedConfirm } from '../ui/useYankedConfirm'
import { YankedChips } from '../ui/YankedChips'

interface Props {
  repoId: string
  blueprintId: string
  onClose: () => void
  folders: { id: string; name: string }[]
}

export function BlueprintDetailDialog({ repoId, blueprintId, onClose, folders }: Props) {
  const [installOpen, setInstallOpen] = useState(false)
  const [updateError, setUpdateError] = useState<string | null>(null)
  const [updateMissing, setUpdateMissing] = useState<string[] | null>(null)
  const [updateScriptApproved, setUpdateScriptApproved] = useState(false)
  const [updateAskedScriptNodes, setUpdateAskedScriptNodes] = useState<string[] | null>(null)
  const [updateDraftDiscardAsked, setUpdateDraftDiscardAsked] = useState(false)
  const [updateDraftDiscardConfirmed, setUpdateDraftDiscardConfirmed] = useState(false)

  const detailQuery = useQuery({
    queryKey: queryKeys.blueprintDetails(repoId, blueprintId),
    queryFn: ({ signal }) => apiClient.blueprints.getBlueprintDetails(repoId, blueprintId, signal),
  })

  const installationsQuery = useQuery({
    queryKey: queryKeys.blueprintInstallations,
    queryFn: ({ signal }) => apiClient.blueprints.listInstallations(signal),
  })

  const detail = detailQuery.data

  const installation = useMemo(
    () =>
      (installationsQuery.data ?? []).find(
        (i) => i.repositoryId === repoId && i.blueprintId === blueprintId,
      ),
    [installationsQuery.data, repoId, blueprintId],
  )

  const movesToYanked = Boolean(
    detail?.yanked && detail.installedVersion && detail.installedVersion !== detail.version,
  )
  const canUpdate = Boolean(detail?.updateAvailable) || movesToYanked
  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()

  const showUpdateScriptApproval =
    needsScriptApproval(detail?.trustLevel, detail?.hasCSharpScriptNodes) || updateAskedScriptNodes !== null

  const updateMutation = useMutation({
    mutationFn: () => {
      if (!installation) throw new Error('No installation to update.')
      return apiClient.blueprints.updateInstallation(
        installation.id,
        showUpdateScriptApproval && updateScriptApproved ? true : undefined,
        updateDraftDiscardAsked && updateDraftDiscardConfirmed ? true : undefined,
      )
    },
    onSuccess: (result) => {
      if (result.requiresNewBindings) {
        setUpdateMissing(result.missingInputNames)
        return
      }
      setUpdateError(null)
      setUpdateMissing(null)
      setUpdateAskedScriptNodes(null)
      setUpdateScriptApproved(false)
      setUpdateDraftDiscardAsked(false)
      setUpdateDraftDiscardConfirmed(false)
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintInstallations })
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      void queryClient.invalidateQueries({
        queryKey: queryKeys.blueprintDetails(repoId, blueprintId),
      })
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
    },
    onError: (e: Error) => {
      const asked = scriptApprovalAsked(e)
      if (asked) {
        setUpdateAskedScriptNodes(asked)
        setUpdateError(null)
        return
      }
      if (draftDiscardAsked(e)) {
        setUpdateDraftDiscardAsked(true)
        setUpdateError(null)
        return
      }
      setUpdateError(e.message ?? 'Update failed')
    },
  })

  return (
    <>
      <Dialog open={!installOpen} onClose={onClose} maxWidth="sm" fullWidth>
        <DialogTitle>Blueprint details</DialogTitle>
        <DialogContent>
          {detailQuery.isLoading && (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
              <CircularProgress />
            </Box>
          )}
          {detailQuery.isError && (
            <Alert severity="error">
              {(detailQuery.error as Error).message ?? 'Failed to load blueprint details'}
            </Alert>
          )}
          {detail && (
            <Stack spacing={2} sx={{ mt: 1 }}>
              {detail.isTampered && (
                <Alert severity="error" icon={<WarningAmberIcon />}>
                  This blueprint&apos;s checksum does not match the manifest. Installation is disabled.
                </Alert>
              )}
              {!detail.isTampered && detail.trustLevel === 'Community' && detail.hasCSharpScriptNodes && (
                <Alert severity="warning">
                  This blueprint contains custom script nodes. Review carefully before installing.
                </Alert>
              )}
              {canUpdate && (
                <Alert
                  severity={movesToYanked ? 'warning' : 'info'}
                  icon={<UpdateIcon />}
                  action={
                    installation ? (
                      <Button
                        size="small"
                        onClick={() => confirmIfYanked(detail.yanked, detail.version, () => updateMutation.mutate())}
                        disabled={
                          updateMutation.isPending
                          || (showUpdateScriptApproval && !updateScriptApproved)
                          || (updateDraftDiscardAsked && !updateDraftDiscardConfirmed)
                        }
                      >
                        {updateMutation.isPending ? 'Updating…' : 'Update'}
                      </Button>
                    ) : null
                  }
                >
                  {movesToYanked ? `Version ${detail.version} is yanked.` : 'An update is available.'} Installed: {detail.installedVersion}
                </Alert>
              )}
              {updateAskedScriptNodes && <ScriptApprovalAskedNotice nodeIds={updateAskedScriptNodes} />}
              {canUpdate && installation && showUpdateScriptApproval && (
                <ScriptApprovalCheckbox
                  checked={updateScriptApproved}
                  onChange={setUpdateScriptApproved}
                />
              )}
              {canUpdate && installation && updateDraftDiscardAsked && (
                <DraftDiscardConfirm
                  action="update"
                  checked={updateDraftDiscardConfirmed}
                  onChange={setUpdateDraftDiscardConfirmed}
                />
              )}
              {updateMissing && updateMissing.length > 0 && (
                <Alert severity="warning">
                  The new version adds inputs that need new bindings: {updateMissing.join(', ')}.
                  Open the install dialog to provide them.
                </Alert>
              )}
              {updateError && (
                <Alert severity="error" onClose={() => setUpdateError(null)}>{updateError}</Alert>
              )}

              <Box>
                <Typography variant="h6" sx={{ fontWeight: 700 }}>
                  {detail.name}
                </Typography>
                <Typography variant="caption" color="textSecondary">
                  v{detail.version}
                </Typography>
                <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                  <YankedChips {...detail} />
                </Box>
              </Box>

              {detail.author && (
                <Typography variant="body2" color="textSecondary">
                  By {detail.author}
                </Typography>
              )}

              {detail.description && (
                <Typography variant="body2">{detail.description}</Typography>
              )}

              <Divider />

              <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'center' }}>
                <Chip
                  label={repositoryTrustLabel(detail.trustLevel)}
                  color={repositoryTrustColor(detail.trustLevel)}
                  size="small"
                />
                <Typography variant="caption" color="textSecondary">
                  from {detail.repositoryName}
                </Typography>
              </Box>

              {detail.tags.length > 0 && (
                <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                  {detail.tags.map((tag) => (
                    <Chip key={tag} label={tag} size="small" variant="outlined" />
                  ))}
                </Box>
              )}

              {detail.minPlatformVersion && (
                <Typography variant="caption" color="textSecondary">
                  Requires platform v{detail.minPlatformVersion}+
                </Typography>
              )}
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose}>Close</Button>
          {detail && !detail.isTampered && (
            <Button variant="contained" onClick={() => setInstallOpen(true)}>
              Install
            </Button>
          )}
        </DialogActions>
      </Dialog>

      {yankedConfirm}

      {installOpen && detail && (
        <InstallBlueprintDialog
          repoId={repoId}
          blueprintId={blueprintId}
          blueprintName={detail.name}
          blueprintVersion={detail.version}
          yanked={detail.yanked}
          hasCSharpScriptNodes={detail.hasCSharpScriptNodes}
          holdsCSharpScript={contentHoldsScriptBlock(detail.contentJson)}
          trustLevel={detail.trustLevel}
          inputsSchemaJson={detail.inputsSchemaJson}
          folders={folders}
          onClose={() => setInstallOpen(false)}
          onInstalled={() => {
            setInstallOpen(false)
            onClose()
          }}
        />
      )}
    </>
  )
}
