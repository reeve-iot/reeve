import { Fragment, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Paper from '@mui/material/Paper'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import HistoryIcon from '@mui/icons-material/History'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { InstalledBlueprint } from '../../../contracts/generated/blueprints'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import DeleteIcon from '@mui/icons-material/Delete'
import { BlueprintRollbackDialog } from './BlueprintRollbackDialog'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { BLUEPRINT_TABS } from '../../layout/pageTabsConfig'
import { Timestamp } from '../../../lib/Timestamp'

export function InstalledBlueprintsPage() {
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const [rollbackTarget, setRollbackTarget] = useState<InstalledBlueprint | null>(null)
  const [uninstallTarget, setUninstallTarget] = useState<InstalledBlueprint | null>(null)
  const [alsoDeleteWorkflow, setAlsoDeleteWorkflow] = useState(true)
  const [uninstallError, setUninstallError] = useState<string | null>(null)

  const uninstallMutation = useMutation({
    mutationFn: (row: InstalledBlueprint) =>
      apiClient.blueprints.uninstallBlueprint(row.repositoryId, row.blueprintSlug, alsoDeleteWorkflow),
    onSuccess: () => {
      setUninstallTarget(null)
      setUninstallError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.installedBlueprints })
      void queryClient.invalidateQueries({ queryKey: queryKeys.blueprintInstallations })
    },
    onError: (err: unknown) =>
      setUninstallError(err instanceof Error ? err.message : 'Uninstall failed'),
  })
  const [successMessage, setSuccessMessage] = useState<string | null>(null)

  const installedQuery = useQuery({
    queryKey: queryKeys.installedBlueprints,
    queryFn: ({ signal }) => apiClient.blueprints.getInstalledBlueprints(signal),
  })

  const installationsQuery = useQuery({
    queryKey: queryKeys.blueprintInstallations,
    queryFn: ({ signal }) => apiClient.blueprints.listInstallations(signal),
  })

  const installed = installedQuery.data ?? []

  const versionsOf = (row: InstalledBlueprint) => {
    const versions = (installationsQuery.data ?? [])
      .filter((i) => i.repositoryId === row.repositoryId && i.blueprintId === row.blueprintSlug)
      .map((i) => i.installedVersion)
    return versions.length > 0 ? [...new Set(versions)] : [row.installedVersion]
  }

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={BLUEPRINT_TABS} ariaLabel="Blueprints sections" />
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/blueprints/marketplace')}
        sx={{ mb: 1, ml: -2 }}
      >
        Marketplace
      </Button>
      <Box sx={{ mb: 2 }}>
        <PageHeader title="Installed blueprints" subtitle="Blueprints you have installed." />
      </Box>

      {installedQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress />
        </Box>
      )}

      {installedQuery.isError && (
        <Alert severity="error">Failed to load installed blueprints.</Alert>
      )}

      {!installedQuery.isLoading && installed.length === 0 && (
        <Alert severity="info">
          No blueprints installed yet.{' '}
          <Button size="small" onClick={() => navigate('/app/blueprints/marketplace')}>
            Browse marketplace
          </Button>
        </Alert>
      )}

      {installed.length > 0 && (
        <TableContainer component={Paper} variant="outlined">
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Blueprint</TableCell>
                <TableCell>Repository</TableCell>
                <TableCell>Version</TableCell>
                <TableCell>Installed</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {installed.map((row) => (
                <TableRow key={`${row.repositoryId}/${row.blueprintSlug}`} hover>
                  <TableCell>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                      {row.leftCatalogue ? (
                        <Typography variant="body2" sx={{ px: 1 }}>
                          {row.blueprintName}
                        </Typography>
                      ) : (
                        <Button
                          size="small"
                          onClick={() =>
                            navigate(
                              `/app/blueprints/marketplace/${row.repositoryId}/${encodeURIComponent(row.blueprintSlug)}`,
                            )
                          }
                        >
                          {row.blueprintName}
                        </Button>
                      )}
                      {row.leftCatalogue && (
                        <Chip label="Left the catalogue" size="small" color="warning" variant="outlined" />
                      )}
                    </Stack>
                  </TableCell>
                  <TableCell>
                    {row.repositoryName ?? (
                      <Typography variant="body2" color="textSecondary">
                        Repository removed
                      </Typography>
                    )}
                  </TableCell>
                  <TableCell>
                    <Stack direction="row" spacing={0.5}>
                      {versionsOf(row).map((version) => (
                        <Fragment key={version}>
                          <Chip label={version} size="small" variant="outlined" />
                          {row.installedYanked && version === row.installedVersion && (
                            <Chip label="Yanked" size="small" color="warning" />
                          )}
                        </Fragment>
                      ))}
                    </Stack>
                  </TableCell>
                  <TableCell>
                    <Typography variant="caption">
                      <Timestamp value={row.installedAtUtc} />
                    </Typography>
                  </TableCell>
                  <TableCell align="right">
                    {row.priorVersionCount > 0 && (
                      <Button
                        size="small"
                        startIcon={<HistoryIcon />}
                        onClick={() => setRollbackTarget(row)}
                        color="warning"
                      >
                        Rollback
                      </Button>
                    )}
                    <Button
                      size="small"
                      startIcon={<DeleteIcon />}
                      onClick={() => {
                        setUninstallError(null)
                        setAlsoDeleteWorkflow(true)
                        setUninstallTarget(row)
                      }}
                      color="error"
                    >
                      Uninstall
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      <Dialog open={uninstallTarget !== null} onClose={() => setUninstallTarget(null)} maxWidth="xs" fullWidth>
        <DialogTitle>Uninstall {uninstallTarget?.blueprintName}?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            This removes the blueprint installation. The workflow it generated is kept unless you
            also delete it below.
          </DialogContentText>
          <FormControlLabel
            sx={{ mt: 1 }}
            control={
              <Checkbox
                checked={alsoDeleteWorkflow}
                onChange={(e) => setAlsoDeleteWorkflow(e.target.checked)}
              />
            }
            label="Also delete the generated workflow"
          />
          {uninstallError && <Alert severity="error" sx={{ mt: 1 }}>{uninstallError}</Alert>}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setUninstallTarget(null)} disabled={uninstallMutation.isPending}>
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={uninstallMutation.isPending}
            onClick={() => uninstallTarget && uninstallMutation.mutate(uninstallTarget)}
          >
            Uninstall
          </Button>
        </DialogActions>
      </Dialog>

      {rollbackTarget && (
        <BlueprintRollbackDialog
          open={!!rollbackTarget}
          installed={rollbackTarget}
          onClose={() => setRollbackTarget(null)}
          onRolledBack={(toVersion) => {
            setRollbackTarget(null)
            setSuccessMessage(`Rolled back to version ${toVersion}`)
          }}
        />
      )}

      <Snackbar
        open={!!successMessage}
        autoHideDuration={4000}
        onClose={() => setSuccessMessage(null)}
        message={successMessage}
      />
    </Box>
  )
}
