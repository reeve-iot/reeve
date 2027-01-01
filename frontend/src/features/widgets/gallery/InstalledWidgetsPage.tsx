import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import DeleteIcon from '@mui/icons-material/Delete'
import SyncIcon from '@mui/icons-material/Sync'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { queryClient } from '../../../lib/queryClient'
import { WidgetUninstallDialog } from './WidgetUninstallDialog'
import type { WidgetGalleryUpdateCheck } from '../../../contracts/generated/dashboards'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { WIDGET_TABS } from '../../layout/pageTabsConfig'
import { useInstalledWidgetOptions, type InstalledWidgetOption } from '../installedWidgetOptions'
import { Timestamp } from '../../../lib/Timestamp'
import { useYankedConfirm } from '../../ui/useYankedConfirm'
import { widgetSdkRefusal } from '../widgetSdk'

export function InstalledWidgetsPage() {
  const navigate = useNavigate()
  const [uninstallTarget, setUninstallTarget] = useState<InstalledWidgetOption | null>(null)
  const [updateResults, setUpdateResults] = useState<Record<string, WidgetGalleryUpdateCheck>>({})

  const installedQuery = useInstalledWidgetOptions()

  const checkUpdateMutation = useMutation({
    mutationFn: (installationId: string) => apiClient.widgets.checkForUpdates(installationId),
    onSuccess: (result, installationId) => {
      setUpdateResults((prev) => ({ ...prev, [installationId]: result }))
    },
  })

  const updateMutation = useMutation({
    mutationFn: (installationId: string) => apiClient.widgets.updateInstalled(installationId),
    onSuccess: (_result, installationId) => {
      setUpdateResults((prev) => {
        const next = { ...prev }
        delete next[installationId]
        return next
      })
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetInstalled })
    },
  })

  const installations = installedQuery.options
  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()

  const renderUpdate = (inst: InstalledWidgetOption, result: WidgetGalleryUpdateCheck) => {
    const refusal = widgetSdkRefusal(result.sdkCompatibility)
    if (refusal && result.latestVersion !== inst.installedVersion) {
      return (
        <>
          <Box>
            <Chip label={`${result.latestVersion}: ${refusal.label}`} size="small" color="error" />
            <Typography variant="caption" color="textSecondary" component="div">
              {refusal.message}
            </Typography>
          </Box>
          <Button size="small" variant="outlined" disabled>
            Update
          </Button>
        </>
      )
    }
    const yankedUpdate = result.latestYanked && result.latestVersion !== inst.installedVersion
    if (!result.hasUpdate && !yankedUpdate) {
      return <Chip label="Up to date" size="small" color="success" variant="outlined" />
    }
    let label = `Update to ${result.latestVersion}`
    if (yankedUpdate) label = `Version ${result.latestVersion} is yanked`
    else if (result.latestVersion === inst.installedVersion) label = 'Update needed'
    return (
      <>
        <Chip label={label} size="small" color={yankedUpdate ? 'warning' : 'info'} />
        <Button
          size="small"
          variant="outlined"
          onClick={() => confirmIfYanked({ yanked: yankedUpdate, version: result.latestVersion }, () => updateMutation.mutate(inst.installationId))}
          disabled={updateMutation.isPending}
        >
          Update
        </Button>
      </>
    )
  }

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WIDGET_TABS} ariaLabel="Widgets sections" />
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/widgets/gallery')}
        sx={{ mb: 1, ml: -2 }}
      >
        Back to gallery
      </Button>
      <Box sx={{ mb: 3 }}>
        <PageHeader title="Installed widgets" subtitle="Widgets installed from the gallery, and their updates." />
      </Box>

      {installedQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          {installedQuery.error?.message ?? 'Failed to load installed widgets'}
        </Alert>
      )}

      {installedQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress />
        </Box>
      )}

      {!installedQuery.isLoading && installations.length === 0 && (
        <Box sx={{ textAlign: 'center', py: 6 }}>
          <Typography variant="body1" color="textSecondary">
            No widgets installed yet.
          </Typography>
          <Button
            variant="contained"
            sx={{ mt: 2 }}
            onClick={() => navigate('/app/widgets/gallery')}
          >
            Browse gallery
          </Button>
        </Box>
      )}

      {installations.length > 0 && (
        <TableContainer component={Paper} variant="outlined">
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Widget</TableCell>
                <TableCell>Repository</TableCell>
                <TableCell>Version</TableCell>
                <TableCell>Installed</TableCell>
                <TableCell>Update</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {installations.map((inst) => {
                const updateResult = updateResults[inst.installationId]
                const refusal = widgetSdkRefusal(inst.sdkCompatibility)
                return (
                  <TableRow key={inst.installationId} hover>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontWeight: 500 }}>
                        {inst.displayName}
                      </Typography>
                      {inst.displayName !== inst.widgetId && (
                        <Typography variant="caption" color="textSecondary" component="div">
                          {inst.widgetId}
                        </Typography>
                      )}
                      {inst.dashboardReferenceCount > 0 && (
                        <Typography variant="caption" color="textSecondary">
                          Used in {inst.dashboardReferenceCount} dashboard{inst.dashboardReferenceCount !== 1 ? 's' : ''}
                        </Typography>
                      )}
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2">{inst.repositoryName}</Typography>
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2">{inst.installedVersion}</Typography>
                      {inst.installedYanked && <Chip label="Yanked" size="small" color="warning" />}
                      {refusal && (
                        <>
                          <Chip label={refusal.label} size="small" color="error" />
                          <Typography variant="caption" color="textSecondary" component="div">
                            {refusal.message}
                          </Typography>
                        </>
                      )}
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2">
                        <Timestamp value={inst.installedUtc} />
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                        {updateResult ? renderUpdate(inst, updateResult) : null}
                        <IconButton
                          size="small"
                          onClick={() => checkUpdateMutation.mutate(inst.installationId)}
                          disabled={checkUpdateMutation.isPending}
                          title="Check for updates"
                        >
                          <SyncIcon fontSize="small" />
                        </IconButton>
                      </Stack>
                    </TableCell>
                    <TableCell align="right">
                      <IconButton
                        size="small"
                        color="error"
                        onClick={() => setUninstallTarget(inst)}
                        title="Uninstall"
                      >
                        <DeleteIcon fontSize="small" />
                      </IconButton>
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      {yankedConfirm}

      {uninstallTarget && (
        <WidgetUninstallDialog
          installation={uninstallTarget}
          onClose={() => setUninstallTarget(null)}
          onUninstalled={() => {
            setUninstallTarget(null)
            void queryClient.invalidateQueries({ queryKey: queryKeys.widgetInstalled })
          }}
        />
      )}
    </Box>
  )
}
