import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import InputAdornment from '@mui/material/InputAdornment'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TablePagination from '@mui/material/TablePagination'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import SearchIcon from '@mui/icons-material/Search'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { InstallPluginFromRepositoryResponse, PluginRepositoryRelease } from '../../contracts/generated/plugins'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { PluginInstallDialog } from './PluginInstallDialog'
import { PluginReleasePlatforms } from './PluginReleasePlatforms'
import { PluginReleasePython } from './PluginReleasePython'
import { parseManifest, type InstallTarget } from './pluginInstallShared'
import {
  deriveVersionAction,
  deriveVersionStatus,
  filterReleasesByVersion,
  paginate,
} from './pluginVersionActions'
import { Timestamp } from '../../lib/Timestamp'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { usePluginPoolList } from './usePluginPoolList'

interface PluginVersionsSectionProps {
  repositoryId: string
  currentVersion: string | null
  installedVersion?: string | null
  target: InstallTarget
  sourceSwitchFrom?: string | null
  latestVersion: string | null
  canManage: boolean
  blockedTitle?: string
  onInstalled?: (response: InstallPluginFromRepositoryResponse) => void
}

const DEFAULT_PAGE_SIZE = 10

export function PluginVersionsSection({
  repositoryId,
  currentVersion,
  installedVersion = currentVersion,
  target,
  sourceSwitchFrom = null,
  latestVersion,
  canManage,
  blockedTitle,
  onInstalled,
}: PluginVersionsSectionProps) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const poolList = usePluginPoolList(canManage)
  const releasesQuery = useQuery({
    queryKey: queryKeys.pluginRepositoryReleases(repositoryId),
    queryFn: ({ signal }) => apiClient.pluginRepositories.listReleases(repositoryId, signal),
    enabled: Boolean(repositoryId),
  })

  const [search, setSearch] = useState('')
  const [page, setPage] = useState(0)
  const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE)
  const [installTarget, setInstallTarget] = useState<PluginRepositoryRelease | null>(null)
  const [yankedConfirmTarget, setYankedConfirmTarget] = useState<PluginRepositoryRelease | null>(null)

  const releases = useMemo(() => releasesQuery.data ?? [], [releasesQuery.data])
  const filtered = useMemo(() => filterReleasesByVersion(releases, search), [releases, search])

  const lastPage = Math.max(0, Math.ceil(filtered.length / pageSize) - 1)
  if (page > lastPage) setPage(lastPage)

  const pageItems = useMemo(() => paginate(filtered, page, pageSize), [filtered, page, pageSize])

  const handleSearchChange = (value: string) => {
    setSearch(value)
    setPage(0)
  }
  const handleChangePage = (_event: unknown, newPage: number) => setPage(newPage)
  const handleChangePageSize = (event: React.ChangeEvent<HTMLInputElement>) => {
    setPageSize(Number.parseInt(event.target.value, 10))
    setPage(0)
  }

  const handleActionClick = (release: PluginRepositoryRelease) => {
    if (release.isYanked) {
      setYankedConfirmTarget(release)
    } else {
      setInstallTarget(release)
    }
  }

  return (
    <Paper sx={{ p: 2, mt: 3 }} elevation={1} data-testid="plugin-versions-section">
      <Stack
        direction={{ xs: 'column', sm: 'row' }}
        sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between', gap: 1, mb: 2 }}
      >
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Versions</Typography>
          <Typography variant="caption" color="textSecondary">
            Install any version — update to a newer one or roll back to an older one.
          </Typography>
        </Box>
        <TextField
          size="small"
          label="Search versions"
          value={search}
          onChange={(e) => handleSearchChange(e.target.value)}
          slotProps={{
            input: {
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            },
            htmlInput: { 'aria-label': 'search versions' },
          }}
          sx={{ minWidth: { xs: '100%', sm: 220 } }}
        />
      </Stack>

      {releasesQuery.isLoading ? (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress />
        </Box>
      ) : releasesQuery.error ? (
        <Alert severity="error" role="alert">{(releasesQuery.error as Error).message}</Alert>
      ) : releases.length === 0 ? (
        <Typography variant="body2" color="textSecondary" sx={{ py: 2 }}>
          No versions in the repository.
        </Typography>
      ) : (
        <TableContainer component={Paper} variant="outlined">
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Version</TableCell>
                <TableCell>Released</TableCell>
                <TableCell>Status</TableCell>
                <TableCell align="right">Action</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {pageItems.length === 0 ? (
                <TableRow>
                  <TableCell colSpan={4}>
                    <Typography variant="body2" color="textSecondary" sx={{ py: 1 }}>
                      No versions match your search.
                    </Typography>
                  </TableCell>
                </TableRow>
              ) : (
                pageItems.map((release) => {
                  const status = deriveVersionStatus(release.version, currentVersion, latestVersion, release.isYanked)
                  const action = deriveVersionAction(release.version, currentVersion)
                  return (
                    <TableRow
                      key={release.id}
                      hover
                      selected={status.installed}
                      data-testid={`version-row-${release.version}`}
                    >
                      <TableCell>
                        <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{release.version}</Typography>
                        <PluginReleasePlatforms manifest={parseManifest(release.manifestJson)} refusal={release.platformRefusal} />
                        <PluginReleasePython python={release.python} />
                      </TableCell>
                      <TableCell><Timestamp value={release.releasedAtUtc} fallback="Not reported" /></TableCell>
                      <TableCell>
                        <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap' }}>
                          {status.installed && <Chip size="small" color="primary" label="Installed" />}
                          {status.latest && <Chip size="small" color="success" variant="outlined" label="Latest" />}
                          {status.yanked && <Chip size="small" color="warning" label="Yanked" />}
                        </Stack>
                      </TableCell>
                      <TableCell align="right">
                        <Button
                          size="small"
                          variant={action.kind === 'rollback' ? 'outlined' : 'contained'}
                          color={action.kind === 'rollback' ? 'warning' : 'primary'}
                          disabled={action.disabled || !canManage || poolList.installBlocked || blockedTitle !== undefined || Boolean(release.platformRefusal ?? release.python?.refusal)}
                          onClick={() => handleActionClick(release)}
                          data-testid={`version-action-${release.version}`}
                          title={canManage ? (poolList.installBlockedReason ?? blockedTitle ?? release.platformRefusal ?? release.python?.refusal ?? undefined) : pluginInstallOn ? 'Requires the integrations.manage permission' : CAPABILITY_SWITCHED_OFF_TITLE}
                        >
                          {action.label}
                        </Button>
                      </TableCell>
                    </TableRow>
                  )
                })
              )}
            </TableBody>
          </Table>
          <TablePagination
            rowsPerPageOptions={[10, 25, 50]}
            component="div"
            count={filtered.length}
            rowsPerPage={pageSize}
            page={page}
            onPageChange={handleChangePage}
            onRowsPerPageChange={handleChangePageSize}
            labelRowsPerPage="Per page:"
          />
        </TableContainer>
      )}

      <ConfirmDialog
        open={Boolean(yankedConfirmTarget)}
        title="Yanked version"
        message={
          yankedConfirmTarget
            ? `This version (${yankedConfirmTarget.version}) has been yanked. Install it anyway?`
            : ''
        }
        confirmLabel="Install anyway"
        cancelLabel="Cancel"
        onConfirm={() => {
          setInstallTarget(yankedConfirmTarget)
          setYankedConfirmTarget(null)
        }}
        onCancel={() => setYankedConfirmTarget(null)}
      />

      <PluginInstallDialog
        open={Boolean(installTarget)}
        seedKey={installTarget?.id ?? null}
        repositoryId={repositoryId}
        version={installTarget?.version ?? null}
        manifestJson={installTarget?.manifestJson ?? null}
        sha256={installTarget?.sha256 ?? null}
        target={target}
        sourceSwitchFrom={sourceSwitchFrom}
        currentVersion={currentVersion}
        installedVersion={installedVersion}
        title={installTarget ? `Install version ${installTarget.version}` : undefined}
        onClose={() => setInstallTarget(null)}
        onInstalled={(response) => {
          onInstalled?.(response)
        }}
      />
    </Paper>
  )
}
