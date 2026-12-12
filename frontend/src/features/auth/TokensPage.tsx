import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormGroup from '@mui/material/FormGroup'
import FormLabel from '@mui/material/FormLabel'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import ContentCopyIcon from '@mui/icons-material/ContentCopy'
import DeleteOutlinedIcon from '@mui/icons-material/DeleteOutlined'
import { apiClient } from '../../lib/api'
import { PageHeader } from '../../components/PageHeader'
import { copyToClipboard } from '../../lib/clipboard'
import { queryKeys } from '../../lib/queryKeys'
import type {
  CreatePersonalAccessTokenRequest,
  PatDeviceFilter,
  PatDeviceFilterMode,
  PersonalAccessToken,
} from '../../contracts/generated/identity'
import { Timestamp } from '../../lib/Timestamp'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from './authStore'

function groupPermissions(codes: string[]): { label: string; codes: string[] }[] {
  const groups = new Map<string, string[]>()
  for (const code of codes) {
    const prefix = code.split('.')[0] ?? code
    const label = prefix.charAt(0).toUpperCase() + prefix.slice(1)
    const existing = groups.get(label)
    if (existing) {
      existing.push(code)
    } else {
      groups.set(label, [code])
    }
  }
  return Array.from(groups, ([label, groupCodes]) => ({ label, codes: groupCodes }))
}

interface CreateDialogState {
  open: boolean
  name: string
  expiresAtUtc: string
  fullAccess: boolean
  permissions: Set<string>
  deviceMode: PatDeviceFilterMode
  deviceIdsCsv: string
  groupIdsCsv: string
  ipAllowlistRaw: string
  notes: string
  errorMessage: string | null
}

interface RevealDialogState {
  open: boolean
  token: string | null
  name: string | null
  warnings: string[] | null
  copied: boolean
}

interface RevokeDialogState {
  open: boolean
  token: PersonalAccessToken | null
}

const initialCreateState: CreateDialogState = {
  open: false,
  name: '',
  expiresAtUtc: '',
  fullAccess: true,
  permissions: new Set<string>(),
  deviceMode: 'all',
  deviceIdsCsv: '',
  groupIdsCsv: '',
  ipAllowlistRaw: '',
  notes: '',
  errorMessage: null,
}

const initialRevealState: RevealDialogState = {
  open: false,
  token: null,
  name: null,
  warnings: null,
  copied: false,
}

const initialRevokeState: RevokeDialogState = {
  open: false,
  token: null,
}

function parseIdCsv(value: string): string[] {
  return value
    .split(/[\s,]+/)
    .map((entry) => entry.trim())
    .filter((entry) => entry.length > 0)
}

function parseIpAllowlistInput(value: string): string[] {
  return value
    .split(/\n+/)
    .map((entry) => entry.trim())
    .filter((entry) => entry.length > 0)
}

const CIDR_PATTERN = /^[0-9A-Fa-f:.]+(?:\/\d{1,3})?$/

function buildDeviceFilter(state: CreateDialogState): { devices: PatDeviceFilter | null; error: string | null } {
  if (state.deviceMode === 'all') {
    return { devices: { mode: 'all' }, error: null }
  }
  if (state.deviceMode === 'groups') {
    const ids = parseIdCsv(state.groupIdsCsv)
    if (ids.length === 0) {
      return { devices: null, error: 'List at least one group id, or switch to "all devices".' }
    }
    return { devices: { mode: 'groups', groupIds: ids }, error: null }
  }
  const ids = parseIdCsv(state.deviceIdsCsv)
  if (ids.length === 0) {
    return { devices: null, error: 'List at least one device id, or switch to "all devices".' }
  }
  return { devices: { mode: 'devices', deviceIds: ids }, error: null }
}

function buildScopes(state: CreateDialogState): {
  scopes: CreatePersonalAccessTokenRequest['scopes']
  error: string | null
} {
  if (state.fullAccess) return { scopes: null, error: null }
  const perms = Array.from(state.permissions)
  if (perms.length === 0) {
    return { scopes: null, error: 'Select at least one permission, or re-enable Full access.' }
  }
  const { devices, error } = buildDeviceFilter(state)
  if (error !== null || devices === null) return { scopes: null, error }
  return { scopes: { permissions: perms, devices }, error: null }
}

function buildCreatePayload(state: CreateDialogState): {
  payload: CreatePersonalAccessTokenRequest | null
  error: string | null
} {
  if (!state.name.trim()) {
    return { payload: null, error: 'Token name is required.' }
  }

  const { scopes, error: scopesError } = buildScopes(state)
  if (scopesError !== null) {
    return { payload: null, error: scopesError }
  }

  const ipAllowlist = parseIpAllowlistInput(state.ipAllowlistRaw)
  const invalidEntry = ipAllowlist.find((entry) => !CIDR_PATTERN.test(entry))
  if (invalidEntry !== undefined) {
    return { payload: null, error: `IP allowlist entry "${invalidEntry}" is not a valid CIDR.` }
  }

  const notes = state.notes.trim()
  if (notes.length > 500) {
    return { payload: null, error: 'Notes must be at most 500 characters.' }
  }

  const expiresAtUtc = state.expiresAtUtc.trim() ? new Date(state.expiresAtUtc).toISOString() : null

  return {
    payload: {
      name: state.name.trim(),
      expiresAtUtc,
      scopes,
      ipAllowlist: ipAllowlist.length > 0 ? ipAllowlist : null,
      notes: notes.length > 0 ? notes : null,
    },
    error: null,
  }
}

function describePermissions(scope: PersonalAccessToken['scopes']): string {
  if (!scope || (scope.permissions.length === 1 && scope.permissions[0] === '*')) return 'All permissions'
  return `${scope.permissions.length} permission${scope.permissions.length === 1 ? '' : 's'}`
}

function describeDevices(scope: PersonalAccessToken['scopes']): string {
  if (scope?.devices.mode === 'groups') {
    const count = scope.devices.groupIds?.length ?? 0
    return `${count} group${count === 1 ? '' : 's'}`
  }
  if (scope?.devices.mode === 'devices') {
    const count = scope.devices.deviceIds?.length ?? 0
    return `${count} device${count === 1 ? '' : 's'}`
  }
  return 'All devices'
}

function describeScope(token: PersonalAccessToken): { permissions: string; devices: string; ip: string; json: string } {
  const scope = token.scopes ?? null
  const ipList = token.ipAllowlist ?? null

  const permissions = describePermissions(scope)
  const devices = describeDevices(scope)

  const ip = ipList && ipList.length > 0 ? 'IP-pinned' : 'No IP restriction'

  const json = JSON.stringify(
    {
      scopes: scope,
      ipAllowlist: ipList,
      notes: token.notes ?? null,
    },
    null,
    2,
  )

  return { permissions, devices, ip, json }
}

export function TokensPage() {
  const queryClient = useQueryClient()
  const tokensOn = useIsCapabilityOn('personalAccessTokens')
  const [createState, setCreateState] = useState<CreateDialogState>(initialCreateState)
  const [revealState, setRevealState] = useState<RevealDialogState>(initialRevealState)
  const [revokeState, setRevokeState] = useState<RevokeDialogState>(initialRevokeState)

  const tokensQuery = useQuery({
    queryKey: queryKeys.personalAccessTokens.list,
    queryFn: ({ signal }) => apiClient.personalAccessTokens.list(signal),
  })

  const assignablePermissionsQuery = useQuery({
    queryKey: queryKeys.personalAccessTokens.assignablePermissions,
    queryFn: ({ signal }) => apiClient.personalAccessTokens.assignablePermissions(signal),
    staleTime: 5 * 60 * 1000,
  })

  const permissionGroups = useMemo(
    () => groupPermissions(assignablePermissionsQuery.data ?? []),
    [assignablePermissionsQuery.data],
  )

  const createMutation = useMutation({
    mutationFn: apiClient.personalAccessTokens.create,
    onSuccess: async (response) => {
      setCreateState(initialCreateState)
      setRevealState({
        open: true,
        token: response.token,
        name: response.name,
        warnings: response.warnings ?? null,
        copied: false,
      })
      await queryClient.invalidateQueries({ queryKey: queryKeys.personalAccessTokens.list })
    },
    onError: (error: Error) => {
      setCreateState((current) => ({ ...current, errorMessage: error.message }))
    },
  })

  const revokeMutation = useMutation({
    mutationFn: (tokenId: string) => apiClient.personalAccessTokens.revoke(tokenId),
    onSuccess: async () => {
      setRevokeState(initialRevokeState)
      await queryClient.invalidateQueries({ queryKey: queryKeys.personalAccessTokens.list })
    },
  })

  function handleSubmitCreate(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    const { payload, error } = buildCreatePayload(createState)
    if (error || !payload) {
      setCreateState((current) => ({ ...current, errorMessage: error }))
      return
    }
    createMutation.mutate(payload)
  }

  async function handleCopyToken() {
    if (!revealState.token) {
      return
    }
    const ok = await copyToClipboard(revealState.token)
    setRevealState((current) => ({ ...current, copied: ok }))
  }

  function handleCloseReveal() {
    setRevealState(initialRevealState)
  }

  function togglePermission(code: string) {
    setCreateState((current) => {
      const next = new Set(current.permissions)
      if (next.has(code)) {
        next.delete(code)
      } else {
        next.add(code)
      }
      return { ...current, permissions: next }
    })
  }

  const tokens = useMemo(() => tokensQuery.data ?? [], [tokensQuery.data])

  const tokenSummaries = useMemo(() => tokens.map((token) => ({ token, summary: describeScope(token) })), [tokens])

  return (
    <Box sx={{ p: { xs: 2, md: 3 } }}>
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="API tokens"
          subtitle="Personal access tokens for scripts and automation. Treat tokens like passwords."
          primaryAction={
            <Button
              variant="contained"
              color="primary"
              disabled={!tokensOn}
              title={tokensOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
              onClick={() => setCreateState({ ...initialCreateState, open: true })}
            >
              Create token
            </Button>
          }
        />
      </Box>
      {tokensOn ? null : <CapabilitySwitchedOffNotice />}

      <Paper variant="outlined">
        <TableContainer>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Name</TableCell>
                <TableCell>Prefix</TableCell>
                <TableCell>Scope</TableCell>
                <TableCell>Created</TableCell>
                <TableCell>Last used</TableCell>
                <TableCell>Expires</TableCell>
                <TableCell>Status</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {tokensQuery.isLoading && (
                <TableRow>
                  <TableCell colSpan={8} align="center">
                    Loading…
                  </TableCell>
                </TableRow>
              )}
              {!tokensQuery.isLoading && tokens.length === 0 && (
                <TableRow>
                  <TableCell colSpan={8} align="center">
                    <Typography variant="body2" color="textSecondary">
                      No tokens yet. Create one to start scripting against the API.
                    </Typography>
                  </TableCell>
                </TableRow>
              )}
              {tokenSummaries.map(({ token, summary }) => {
                const isRevoked = token.revokedAtUtc !== null
                const isExpired = token.expiresAtUtc !== null && new Date(token.expiresAtUtc) <= new Date()
                let status: { label: string; color: 'success' | 'default' | 'warning' | 'error' } = {
                  label: 'Active',
                  color: 'success',
                }
                if (isRevoked) {
                  status = { label: 'Revoked', color: 'default' }
                } else if (isExpired) {
                  status = { label: 'Expired', color: 'warning' }
                }
                return (
                  <TableRow key={token.id}>
                    <TableCell>{token.name}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace' }}>{token.prefix}</TableCell>
                    <TableCell>
                      <Tooltip
                        title={<pre style={{ whiteSpace: 'pre-wrap', margin: 0 }}>{summary.json}</pre>}
                        placement="top"
                      >
                        <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap', gap: 0.5 }}>
                          <Chip size="small" label={summary.permissions} variant="outlined" />
                          <Chip size="small" label={summary.devices} variant="outlined" />
                          <Chip
                            size="small"
                            label={summary.ip}
                            variant="outlined"
                            color={summary.ip === 'IP-pinned' ? 'primary' : 'default'}
                          />
                        </Stack>
                      </Tooltip>
                    </TableCell>
                    <TableCell><Timestamp value={token.createdAtUtc} /></TableCell>
                    <TableCell><Timestamp value={token.lastUsedAtUtc} /></TableCell>
                    <TableCell><Timestamp value={token.expiresAtUtc} variant="absolute" /></TableCell>
                    <TableCell>
                      <Chip size="small" label={status.label} color={status.color} />
                    </TableCell>
                    <TableCell align="right">
                      <Tooltip title={isRevoked ? 'Already revoked' : 'Revoke token'}>
                        <span>
                          <IconButton
                            aria-label={`Revoke ${token.name}`}
                            size="small"
                            disabled={isRevoked}
                            onClick={() => setRevokeState({ open: true, token })}
                          >
                            <DeleteOutlinedIcon fontSize="small" />
                          </IconButton>
                        </span>
                      </Tooltip>
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      </Paper>

      <Dialog open={createState.open} onClose={() => setCreateState(initialCreateState)} fullWidth maxWidth="md">
        <Box component="form" onSubmit={handleSubmitCreate}>
          <DialogTitle>Create personal access token</DialogTitle>
          <DialogContent>
            <Stack spacing={2} sx={{ mt: 1 }}>
              <TextField
                label="Name"
                value={createState.name}
                onChange={(event) => setCreateState((current) => ({ ...current, name: event.target.value }))}
                fullWidth
                autoFocus
                placeholder="ci-pipeline"
              />
              <TextField
                label="Expires (UTC, optional)"
                type="datetime-local"
                value={createState.expiresAtUtc}
                onChange={(event) =>
                  setCreateState((current) => ({ ...current, expiresAtUtc: event.target.value }))
                }
                fullWidth
                slotProps={{ inputLabel: { shrink: true } }}
                helperText="Leave blank for a non-expiring token. You can revoke it manually at any time."
              />

              <FormControlLabel
                control={
                  <Switch
                    checked={createState.fullAccess}
                    onChange={(event) =>
                      setCreateState((current) => ({ ...current, fullAccess: event.target.checked }))
                    }
                  />
                }
                label="Full access (default — everything a token is allowed to do)"
              />

              <Alert severity="info" sx={{ mt: 1 }}>
                <strong>What a token can do.</strong> Tokens are for automations and assistants. A
                token never does more than you can do yourself, and a scoped one does only what you
                tick below — so give it the least it needs: it lives in a script or a config file,
                where it is far easier to leak than your password.
              </Alert>

              {!createState.fullAccess && (
                <>
                  <FormControl component="fieldset">
                    <FormLabel component="legend">Permissions</FormLabel>
                    {assignablePermissionsQuery.isError && (
                      <Alert severity="warning" sx={{ mt: 1 }}>
                        Couldn&apos;t load the list of permissions a token can carry. Leave{' '}
                        <strong>full access</strong> on, or try again.
                      </Alert>
                    )}
                    <Stack spacing={1} sx={{ mt: 1 }}>
                      {permissionGroups.map((group) => (
                        <Box key={group.label}>
                          <Typography variant="caption" color="textSecondary">
                            {group.label}
                          </Typography>
                          <FormGroup row>
                            {group.codes.map((code) => (
                              <FormControlLabel
                                key={code}
                                control={
                                  <Checkbox
                                    size="small"
                                    checked={createState.permissions.has(code)}
                                    onChange={() => togglePermission(code)}
                                  />
                                }
                                label={code}
                              />
                            ))}
                          </FormGroup>
                        </Box>
                      ))}
                    </Stack>
                  </FormControl>

                  <FormControl component="fieldset">
                    <FormLabel component="legend">Device scope</FormLabel>
                    <RadioGroup
                      row
                      value={createState.deviceMode}
                      onChange={(event) =>
                        setCreateState((current) => ({
                          ...current,
                          deviceMode: event.target.value as PatDeviceFilterMode,
                        }))
                      }
                    >
                      <FormControlLabel value="all" control={<Radio size="small" />} label="All devices" />
                      <FormControlLabel value="groups" control={<Radio size="small" />} label="Groups (rooms)" />
                      <FormControlLabel value="devices" control={<Radio size="small" />} label="Explicit device list" />
                    </RadioGroup>
                    {createState.deviceMode === 'groups' && (
                      <TextField
                        label="Group ids (one per line)"
                        value={createState.groupIdsCsv}
                        onChange={(event) =>
                          setCreateState((current) => ({ ...current, groupIdsCsv: event.target.value }))
                        }
                        multiline
                        minRows={2}
                        fullWidth
                        sx={{ mt: 1 }}
                      />
                    )}
                    {createState.deviceMode === 'devices' && (
                      <TextField
                        label="Device ids (one per line)"
                        value={createState.deviceIdsCsv}
                        onChange={(event) =>
                          setCreateState((current) => ({ ...current, deviceIdsCsv: event.target.value }))
                        }
                        multiline
                        minRows={2}
                        fullWidth
                        sx={{ mt: 1 }}
                      />
                    )}
                  </FormControl>
                </>
              )}

              <TextField
                label="IP allowlist (one CIDR per line, optional)"
                value={createState.ipAllowlistRaw}
                onChange={(event) =>
                  setCreateState((current) => ({ ...current, ipAllowlistRaw: event.target.value }))
                }
                multiline
                minRows={2}
                fullWidth
                placeholder={'10.0.0.0/8\n192.168.1.42/32'}
                helperText="Leave blank for no IP restriction. Supports IPv4 and IPv6."
              />

              <TextField
                label="Notes (optional, max 500 chars)"
                value={createState.notes}
                onChange={(event) => setCreateState((current) => ({ ...current, notes: event.target.value }))}
                multiline
                minRows={2}
                fullWidth
                placeholder="The CI job / colleague / automation this token belongs to."
              />

              {createState.errorMessage ? <Alert severity="error">{createState.errorMessage}</Alert> : null}
            </Stack>
          </DialogContent>
          <DialogActions>
            <Button onClick={() => setCreateState(initialCreateState)}>Cancel</Button>
            <Button type="submit" variant="contained" disabled={createMutation.isPending}>
              {createMutation.isPending ? 'Creating…' : 'Create token'}
            </Button>
          </DialogActions>
        </Box>
      </Dialog>

      <Dialog open={revealState.open} onClose={handleCloseReveal} fullWidth maxWidth="sm">
        <DialogTitle>Save your new token</DialogTitle>
        <DialogContent>
          <Stack spacing={2}>
            <Alert severity="warning">
              This is the only time you will see this token. Copy it now and store it in your secret manager — once you
              close this dialog, the value cannot be retrieved.
            </Alert>
            <Typography variant="body2" color="textSecondary">
              Name: <strong>{revealState.name}</strong>
            </Typography>
            <TextField
              value={revealState.token ?? ''}
              fullWidth
              multiline
              minRows={2}
              slotProps={{
                input: { readOnly: true, sx: { fontFamily: 'monospace' } },
                htmlInput: { 'data-testid': 'token-value' },
              }}
            />
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
              <Button startIcon={<ContentCopyIcon />} onClick={handleCopyToken} variant="outlined">
                Copy to clipboard
              </Button>
              {revealState.copied ? (
                <Typography variant="caption" color="successText">
                  Copied.
                </Typography>
              ) : null}
            </Stack>
            {revealState.warnings && revealState.warnings.length > 0 ? (
              <Alert severity="info">
                <Typography variant="body2" sx={{ fontWeight: 600, mb: 0.5 }}>
                  Issued with warnings:
                </Typography>
                <ul style={{ margin: 0, paddingLeft: '1.25rem' }}>
                  {revealState.warnings.map((warning) => (
                    <li key={warning}>{warning}</li>
                  ))}
                </ul>
              </Alert>
            ) : null}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={handleCloseReveal} variant="contained">
            I have saved the token
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={revokeState.open} onClose={() => setRevokeState(initialRevokeState)} maxWidth="xs" fullWidth>
        <DialogTitle>Revoke token</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Revoking <strong>{revokeState.token?.name}</strong> will immediately invalidate it. Any script or
            integration using this token will start receiving 401 responses. A location reporter that sends no label
            reports as a new presence device under its next token, so automations bound to the old one stop seeing it.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setRevokeState(initialRevokeState)}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            disabled={revokeMutation.isPending}
            onClick={() => revokeState.token && revokeMutation.mutate(revokeState.token.id)}
          >
            {revokeMutation.isPending ? 'Revoking…' : 'Revoke'}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
