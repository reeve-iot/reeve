import { useState } from 'react'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { PageHeader } from '../../components/PageHeader'
import Alert from '@mui/material/Alert'
import Autocomplete from '@mui/material/Autocomplete'
import Snackbar from '@mui/material/Snackbar'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import Chip from '@mui/material/Chip'
import Grid from '@mui/material/Grid'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TablePagination from '@mui/material/TablePagination'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import SearchIcon from '@mui/icons-material/Search'
import FilterAltIcon from '@mui/icons-material/FilterAlt'
import ClearIcon from '@mui/icons-material/Clear'
import DownloadIcon from '@mui/icons-material/Download'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import type { AuditActorFacet, AuditLogFilter } from '../../contracts/generated/identity'
import { Timestamp } from '../../lib/Timestamp'
import { pluralize } from '../../lib/plural'

const FACETS_DEFAULT_WINDOW_MS = 90 * 24 * 60 * 60 * 1000

function actorLabel(actor: AuditActorFacet) {
  return actor.displayName || actor.id
}

export function AuditLogPage() {
  const permissions = usePermissions()
  const canViewAudit = permissions.includes('audit.view')
  const auditLogOn = useIsCapabilityOn('auditLog')

  const [filter, setFilter] = useState<AuditLogFilter>({
    fromUtc: '',
    toUtc: '',
    eventType: '',
    scope: '',
    actorUserId: '',
    actionPrefix: '',
  })

  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(50)
  const [activeFilter, setActiveFilter] = useState<AuditLogFilter>({})
  const [isExporting, setIsExporting] = useState(false)
  const [exportError, setExportError] = useState<string | null>(null)

  const [defaultFacetsFromUtc] = useState(() => new Date(Date.now() - FACETS_DEFAULT_WINDOW_MS).toISOString())
  const facetsFilter = {
    fromUtc: activeFilter.fromUtc ?? defaultFacetsFromUtc,
    ...(activeFilter.toUtc ? { toUtc: activeFilter.toUtc } : {}),
  }
  const facetsQuery = useQuery({
    queryKey: queryKeys.adminAuditFacets(facetsFilter),
    queryFn: () => apiClient.admin.getAuditFacets(facetsFilter),
    enabled: canViewAudit && auditLogOn,
    placeholderData: keepPreviousData,
  })
  const eventTypeOptions = facetsQuery.data?.eventTypes ?? []
  const scopeOptions = facetsQuery.data?.scopes ?? []
  const actorOptions = facetsQuery.data?.actors ?? []
  const selectedActor = actorOptions.find((actor) => actor.id === filter.actorUserId) ?? null

  const auditQuery = useQuery({
    queryKey: queryKeys.adminAudit({ ...activeFilter, page, pageSize }),
    queryFn: () => apiClient.admin.getAudit(activeFilter, { page, pageSize }),
    enabled: canViewAudit && auditLogOn,
  })

  const handleApplyFilter = () => {
    const cleanFilter: AuditLogFilter = {}
    if (filter.fromUtc) cleanFilter.fromUtc = new Date(filter.fromUtc + 'T00:00:00').toISOString()
    if (filter.toUtc) cleanFilter.toUtc = new Date(filter.toUtc + 'T23:59:59').toISOString()
    if (filter.eventType) cleanFilter.eventType = filter.eventType
    if (filter.scope) cleanFilter.scope = filter.scope
    if (filter.actorUserId) cleanFilter.actorUserId = filter.actorUserId
    if (filter.actionPrefix) cleanFilter.actionPrefix = filter.actionPrefix
    setActiveFilter(cleanFilter)
    setPage(1)
  }

  const handleClearFilter = () => {
    setFilter({
      fromUtc: '',
      toUtc: '',
      eventType: '',
      scope: '',
      actorUserId: '',
      actionPrefix: '',
    })
    setActiveFilter({})
    setPage(1)
  }

  const handleChangePage = (_event: unknown, newPage: number) => {
    setPage(newPage + 1)
  }

  const handleChangePageSize = (event: React.ChangeEvent<HTMLInputElement>) => {
    setPageSize(Number.parseInt(event.target.value, 10))
    setPage(1)
  }

  const handleExportCsv = async () => {
    setIsExporting(true)
    setExportError(null)
    try {
      await apiClient.admin.exportAuditCsv(activeFilter)
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Failed to export audit log. Please try again.'
      setExportError(message)
    } finally {
      setIsExporting(false)
    }
  }

  if (!canViewAudit) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Audit log is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not have permission to view audit logs.
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (!auditLogOn) {
    return (
      <Stack spacing={3} sx={{ p: 3 }}>
        <PageHeader title="Audit log" subtitle="Who changed what, and when." />
        <CapabilitySwitchedOffNotice />
      </Stack>
    )
  }

  const paginatedData = auditQuery.data
  const auditEntries = paginatedData?.entries ?? []
  const totalCount = paginatedData?.totalCount ?? 0

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageHeader
        title="Audit log"
        subtitle={
          totalCount > 0
            ? `Who changed what. Showing ${auditEntries.length} of ${pluralize(totalCount, 'record')}.`
            : 'Who changed what, and when.'
        }
      />

      <Card sx={{ p: 2, borderRadius: 2 }}>
        <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1, mb: 2 }}>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            <FilterAltIcon color="action" fontSize="small" />
            <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>Filters</Typography>
          </Box>
          <Button
            variant="outlined"
            size="small"
            startIcon={<DownloadIcon />}
            onClick={handleExportCsv}
            disabled={isExporting || auditQuery.isLoading}
          >
            {isExporting ? 'Exporting...' : 'Export CSV'}
          </Button>
        </Box>
        <Grid container spacing={2} sx={{ alignItems: 'flex-end' }}>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <TextField
              label="From date"
              type="date"
              fullWidth
              size="small"
              value={filter.fromUtc || ''}
              onChange={(e) => setFilter({ ...filter, fromUtc: e.target.value })}
              slotProps={{ inputLabel: { shrink: true } }}
            />
          </Grid>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <TextField
              label="To date"
              type="date"
              fullWidth
              size="small"
              value={filter.toUtc || ''}
              onChange={(e) => setFilter({ ...filter, toUtc: e.target.value })}
              slotProps={{ inputLabel: { shrink: true } }}
            />
          </Grid>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <Autocomplete
              options={eventTypeOptions}
              value={filter.eventType || null}
              onChange={(_event, value) => setFilter({ ...filter, eventType: value ?? '' })}
              size="small"
              renderInput={(params) => <TextField {...params} label="Event type" />}
            />
          </Grid>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <Autocomplete
              options={scopeOptions}
              value={filter.scope || null}
              onChange={(_event, value) => setFilter({ ...filter, scope: value ?? '' })}
              size="small"
              renderInput={(params) => <TextField {...params} label="Scope" />}
            />
          </Grid>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <Autocomplete<AuditActorFacet>
              options={actorOptions}
              value={selectedActor}
              getOptionLabel={actorLabel}
              getOptionKey={(option) => option.id}
              isOptionEqualToValue={(option, value) => option.id === value.id}
              onChange={(_event, value) => setFilter({ ...filter, actorUserId: value?.id ?? '' })}
              size="small"
              renderInput={(params) => <TextField {...params} label="Actor" />}
            />
          </Grid>
          <Grid size={{ xs: 12, sm: 6, md: 2 }}>
            <TextField
              label="Action"
              placeholder="e.g. scene."
              fullWidth
              size="small"
              value={filter.actionPrefix || ''}
              onChange={(e) => setFilter({ ...filter, actionPrefix: e.target.value })}
            />
          </Grid>
          <Grid size={{ xs: 12, md: 2 }}>
            <Stack direction="row" spacing={1}>
              <Button
                variant="contained"
                startIcon={<SearchIcon />}
                onClick={handleApplyFilter}
                fullWidth
              >
                Apply
              </Button>
              <Button
                variant="outlined"
                onClick={handleClearFilter}
                sx={{ minWidth: 0, p: 1 }}
              >
                <ClearIcon fontSize="small" />
              </Button>
            </Stack>
          </Grid>
        </Grid>
      </Card>

      <TableContainer component={Card} elevation={1} sx={{ borderRadius: 2 }}>
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell sx={{ fontWeight: 600 }}>Timestamp</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Event type</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Scope</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Description</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>User</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {auditQuery.isLoading ? (
              <TableRow>
                <TableCell colSpan={5} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">Loading audit entries...</Typography>
                </TableCell>
              </TableRow>
            ) : auditEntries.length === 0 ? (
              <TableRow>
                <TableCell colSpan={5} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">No audit entries found</Typography>
                </TableCell>
              </TableRow>
            ) : (
              auditEntries.map((entry) => (
                <TableRow key={entry.id} hover>
                  <TableCell sx={{ whiteSpace: 'nowrap' }}>
                    <Timestamp value={entry.createdAtUtc} variant="precise" fallback="Not reported" />
                  </TableCell>
                  <TableCell>
                    <Chip
                      label={entry.eventType}
                      size="small"
                      variant="outlined"
                      sx={{ fontFamily: 'monospace', fontSize: '0.75rem' }}
                    />
                  </TableCell>
                  <TableCell>
                    <Typography variant="body2" sx={{ fontWeight: 500 }}>{entry.scope}</Typography>
                  </TableCell>
                  <TableCell>
                    <Typography variant="body2">{entry.description}</Typography>
                    {entry.metadataJson && entry.metadataJson !== '{}' && (
                      <Box
                        component="pre"
                        sx={{
                          mt: 1,
                          p: 1,
                          bgcolor: 'surface.inset',
                          borderRadius: 1,
                          fontSize: '0.7rem',
                          fontFamily: 'monospace',
                          overflowX: 'auto',
                          border: '1px solid',
                          borderColor: 'divider'
                        }}
                      >
                        {(() => {
                          try {
                            return JSON.stringify(JSON.parse(entry.metadataJson!), null, 2)
                          } catch {
                            return entry.metadataJson
                          }
                        })()}
                      </Box>
                    )}
                  </TableCell>
                  <TableCell>
                    <Typography variant="body2" sx={entry.userDisplayName ? undefined : { fontFamily: 'monospace' }}>
                      {entry.userDisplayName || entry.userId || 'System'}
                    </Typography>
                  </TableCell>
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
        <TablePagination
          rowsPerPageOptions={[10, 25, 50, 100]}
          component="div"
          count={totalCount}
          rowsPerPage={pageSize}
          page={page - 1}
          onPageChange={handleChangePage}
          onRowsPerPageChange={handleChangePageSize}
        />
      </TableContainer>

      <Snackbar
        open={!!exportError}
        autoHideDuration={6000}
        onClose={() => setExportError(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}
      >
        <Alert onClose={() => setExportError(null)} severity="error" sx={{ width: '100%' }}>
          {exportError}
        </Alert>
      </Snackbar>
    </Stack>
  )
}
