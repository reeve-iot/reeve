import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useNavigate, useParams } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Link from '@mui/material/Link'
import Paper from '@mui/material/Paper'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import type { PluginRepositoryRelease } from '../../contracts/generated/plugins'
import { PluginInstallDialog } from './PluginInstallDialog'
import { installTargetOf } from './pluginInstallShared'
import { PluginReleasePlatforms } from './PluginReleasePlatforms'
import { PluginReleasePython } from './PluginReleasePython'
import { PluginRepositorySigningKeyPanel } from './PluginRepositorySigningKeyPanel'
import { deriveVersionAction } from './pluginVersionActions'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'
import { NoPluginPoolNotice } from './NoPluginPoolNotice'
import { usePluginPoolList } from './usePluginPoolList'

function parseManifest(raw: string): PluginManifest | null {
  try {
    return JSON.parse(raw) as PluginManifest
  } catch {
    return null
  }
}

const INSTALL_STATE_UNREADABLE_TEXT = 'The install state of this plugin could not be read.'

export function PluginRepositoryDetailPage() {
  const navigate = useNavigate()
  const params = useParams<{ id: string }>()
  const id = params.id ?? ''
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const canView = useCanViewIntegrations()
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const poolList = usePluginPoolList(canManage)

  const reposQuery = useQuery({
    queryKey: queryKeys.pluginRepositories,
    queryFn: ({ signal }) => apiClient.pluginRepositories.list(signal),
    enabled: canView,
  })

  const releasesQuery = useQuery({
    queryKey: queryKeys.pluginRepositoryReleases(id),
    queryFn: ({ signal }) => apiClient.pluginRepositories.listReleases(id, signal),
    enabled: canView && Boolean(id),
  })

  const detailQuery = useQuery({
    queryKey: queryKeys.pluginMarketplaceDetail(id),
    queryFn: ({ signal }) => apiClient.pluginMarketplace.detail(id, signal),
    enabled: canView && Boolean(id),
    retry: false,
  })

  const [installTarget, setInstallTarget] = useState<PluginRepositoryRelease | null>(null)

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin repository management is restricted</Typography>
        </Alert>
      </Box>
    )
  }

  const repo = reposQuery.data?.find((r) => r.id === id)

  if (reposQuery.isLoading || releasesQuery.isLoading || detailQuery.isLoading) {
    return (
      <Box sx={{ p: 3, display: 'flex', justifyContent: 'center' }}>
        <CircularProgress />
      </Box>
    )
  }

  if (!repo) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Repository not found.</Typography>
          <Link component={RouterLink} to="/app/admin/plugin-repositories">Back to repositories</Link>
        </Alert>
      </Box>
    )
  }

  const releases = releasesQuery.data ?? []
  const detail = detailQuery.data ?? null
  const installedHere = detail?.isInstalled ? detail : null
  const switchFrom = detail && !detail.isInstalled ? (detail.installedFrom ?? null) : null
  const dialogTarget = detail ? installTargetOf(detail) : null
  const installStateUnreadable = detailQuery.isError && !detail
  const currentVersion = installedHere ? (installedHere.installedVersion ?? null) : (switchFrom?.installedVersion ?? null)

  return (
    <Box sx={{ p: 3 }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/admin/plugin-repositories')}
        sx={{ mb: 1, ml: -2 }}
      >
        Back to list
      </Button>
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title={repo.displayName}
          subtitle={<Box component="span" sx={{ fontFamily: 'monospace' }}>{repo.slug}</Box>}
        />
      </Box>

      {repo.lastSyncError && (
        <Alert severity="warning" sx={{ mb: 2 }} role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Last sync had an error</Typography>
          <Typography variant="caption" color="textSecondary">{repo.lastSyncError}</Typography>
        </Alert>
      )}

      {installStateUnreadable && (
        <Alert severity="warning" sx={{ mb: 2 }} role="alert">
          {INSTALL_STATE_UNREADABLE_TEXT}
        </Alert>
      )}

      {pluginInstallOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
      {(poolList.noPool || poolList.failed) && <NoPluginPoolNotice sx={{ mb: 2 }} failed={poolList.failed} />}

      <PluginRepositorySigningKeyPanel
        repo={repo}
        canManage={canManage}
        onChanged={() => { void reposQuery.refetch() }}
      />

      {releases.length === 0 ? (
        <Paper sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body1" color="textSecondary">
            No releases cached yet. Trigger a sync from the repositories page.
          </Typography>
        </Paper>
      ) : (
        <TableContainer component={Paper}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Version</TableCell>
                <TableCell>Plugin type</TableCell>
                <TableCell>Released</TableCell>
                <TableCell>Asset</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {releases.map((release) => {
                const manifest = parseManifest(release.manifestJson)
                const action = switchFrom
                  ? { label: 'Switch source', disabled: false }
                  : deriveVersionAction(release.version, currentVersion)
                return (
                  <TableRow key={release.id} hover>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{release.version}</Typography>
                      {release.isYanked && <Chip size="small" color="warning" label="yanked" sx={{ ml: 1 }} />}
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                        {manifest?.pluginTypeId ?? '—'}
                      </Typography>
                    </TableCell>
                    <TableCell><Timestamp value={release.releasedAtUtc} /></TableCell>
                    <TableCell>
                      <Typography variant="caption" sx={{ fontFamily: 'monospace' }}>{manifest?.executable ?? manifest?.dllAssetName ?? '—'}</Typography>
                      <PluginReleasePlatforms manifest={manifest} refusal={release.platformRefusal} />
                      <PluginReleasePython python={release.python} />
                    </TableCell>
                    <TableCell align="right">
                      {canManage ? (
                        <Button
                          size="small"
                          variant="contained"
                          onClick={() => setInstallTarget(release)}
                          disabled={release.isYanked || action.disabled || Boolean(release.platformRefusal ?? release.python?.refusal) || !pluginInstallOn || poolList.installBlocked || dialogTarget === null}
                          title={
                            pluginInstallOn
                              ? (installStateUnreadable ? INSTALL_STATE_UNREADABLE_TEXT : poolList.installBlockedReason ?? release.platformRefusal ?? release.python?.refusal ?? undefined)
                              : CAPABILITY_SWITCHED_OFF_TITLE
                          }
                          data-testid={`release-action-${release.version}`}
                        >
                          {action.label}
                        </Button>
                      ) : null}
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      {canManage && dialogTarget && (
        <PluginInstallDialog
          open={Boolean(installTarget)}
          seedKey={installTarget?.id ?? null}
          repositoryId={repo.id}
          version={installTarget?.version ?? null}
          manifestJson={installTarget?.manifestJson ?? null}
          sha256={installTarget?.sha256 ?? null}
          target={dialogTarget}
          currentVersion={currentVersion}
          installedVersion={installedHere?.installedVersion ?? null}
          sourceSwitchFrom={switchFrom?.slug ?? null}
          title={switchFrom ? 'Switch plugin source' : undefined}
          onClose={() => setInstallTarget(null)}
        />
      )}
    </Box>
  )
}
