import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import type { ZodError } from 'zod'
import Alert from '@mui/material/Alert'
import Autocomplete from '@mui/material/Autocomplete'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormGroup from '@mui/material/FormGroup'
import FormHelperText from '@mui/material/FormHelperText'
import FormLabel from '@mui/material/FormLabel'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'

import { FindingList } from '../alerts/FindingList'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import {
  babyMonitorProfileRequestSchema,
  type BabyMonitorProfileRequest,
} from '../../contracts/babyMonitorContracts'
import type { BabyMonitorCandidate, BabyMonitorProfile } from '../../contracts/generated/home'
import {
  COMMON_SOUND_CLASSES,
  DEFAULT_MOTION_MIN_SECONDS,
  reactsToSomething,
  requestFromForm,
  type BabyMonitorFormState,
} from './babyMonitorForm'
import { DecimalField } from '../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

interface Props {
  title: string
  profileId?: string
  initial: BabyMonitorFormState
  knownMembers: BabyMonitorProfile['members']
  cameraRemoved?: boolean
  saving: boolean
  error: string | null
  onCancel: () => void
  onSave: (request: BabyMonitorProfileRequest) => void
}

interface MemberRow {
  userId: string
  displayName: string
  inactive: boolean
  access?: BabyMonitorCandidate['cameraAccess']
}

type Issue = ZodError['issues'][number]

interface NumericRange {
  min: number
  max: number
  whole: boolean
}
const QUIET_MINUTES_RANGE: NumericRange = { min: 1, max: 60, whole: true }
const MOTION_MIN_SECONDS_RANGE: NumericRange = { min: 5, max: 600, whole: true }
const REMINDER_MINUTES_RANGE: NumericRange = { min: 1, max: 120, whole: true }
const OVERRIDE_COUNT_RANGE: NumericRange = { min: 1, max: 20, whole: true }
const OVERRIDE_WINDOW_SECONDS_RANGE: NumericRange = { min: 1, max: 300, whole: true }
const OVERRIDE_MIN_CONFIDENCE_RANGE: NumericRange = { min: 0, max: 1, whole: false }

function issueAt(issues: Issue[], path: readonly (string | number)[]): Issue | undefined {
  return issues.find((issue) => issue.path.length === path.length && issue.path.every((seg, i) => seg === path[i]))
}

function motionMinSecondsHelp(seconds: number): string {
  return `Sustained motion alarms ${seconds} s after it starts. A movement lingers for the off-delay + ~5 s, so ${seconds} s − off-delay − 5 s of it suffices; a long off-delay makes brief movements alarm.`
}

function numericIssueMessage(issue: Issue | undefined, range: NumericRange): string | undefined {
  if (!issue) return undefined
  if (issue.code === 'invalid_type') return range.whole ? 'Enter a whole number' : 'Enter a number'
  if (issue.code === 'too_small' || issue.code === 'too_big') return `Between ${range.min} and ${range.max}`
  return issue.message
}

function nameIssueMessage(issue: Issue | undefined): string | undefined {
  if (!issue) return undefined
  if (issue.code === 'too_big') return 'At most 100 characters'
  return issue.message
}

function soundClassesIssueMessage(issues: Issue[]): string | undefined {
  const issue = issues.find((candidate) => candidate.path[0] === 'soundClasses')
  if (!issue) return undefined
  if (issue.code === 'too_big') {
    const maximum = (issue as { maximum?: number }).maximum
    return issue.path.length > 1 ? `Each sound must be at most ${maximum} characters` : `At most ${maximum} sounds`
  }
  return issue.message
}

function accessCaption(row: MemberRow): string | null {
  if (row.access === 'none') return 'cannot see this camera'
  if (row.access === 'time-limited') return 'only at certain times'
  return null
}

type FormSetter = <K extends keyof BabyMonitorFormState>(key: K, value: BabyMonitorFormState[K]) => void

function numberFieldValue(value: number): number | '' {
  return Number.isNaN(value) ? '' : value
}

interface AdvancedThresholdErrors {
  overrideCountError: string | undefined
  overrideWindowSecondsError: string | undefined
  overrideMinConfidenceError: string | undefined
}

function renderAdvancedThresholds(form: BabyMonitorFormState, set: FormSetter, errors: AdvancedThresholdErrors) {
  const { overrideCountError, overrideWindowSecondsError, overrideMinConfidenceError } = errors
  return (
  <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
    <TextField
      size="small"
      type="number"
      label="Detections"
      value={numberFieldValue(form.overrideCount)}
      error={Boolean(overrideCountError)}
      helperText={overrideCountError}
      slotProps={{ htmlInput: { min: OVERRIDE_COUNT_RANGE.min, max: OVERRIDE_COUNT_RANGE.max, step: 1 } }}
      onChange={(e) => set('overrideCount', (e.target as HTMLInputElement).valueAsNumber)}
    />
    <TextField
      size="small"
      type="number"
      label="Within (s)"
      value={numberFieldValue(form.overrideWindowSeconds)}
      error={Boolean(overrideWindowSecondsError)}
      helperText={overrideWindowSecondsError}
      slotProps={{ htmlInput: { min: OVERRIDE_WINDOW_SECONDS_RANGE.min, max: OVERRIDE_WINDOW_SECONDS_RANGE.max, step: 1 } }}
      onChange={(e) => set('overrideWindowSeconds', (e.target as HTMLInputElement).valueAsNumber)}
    />
    <DecimalField
      size="small"
      label="Min confidence"
      value={form.overrideMinConfidence}
      error={Boolean(overrideMinConfidenceError)}
      helperText={overrideMinConfidenceError}
      onChange={(value) => set('overrideMinConfidence', value ?? Number.NaN)}
    />
  </Stack>
  )
}

function renderMotionField(form: BabyMonitorFormState, set: FormSetter, motionMinSecondsError: string | undefined) {
  return (
  <TextField
    size="small"
    type="number"
    label="Motion lasting at least (s)"
    value={numberFieldValue(form.motionMinSeconds)}
    error={Boolean(motionMinSecondsError)}
    helperText={motionMinSecondsError ?? motionMinSecondsHelp(form.motionMinSeconds)}
    slotProps={{ htmlInput: { min: MOTION_MIN_SECONDS_RANGE.min, max: MOTION_MIN_SECONDS_RANGE.max, step: 1 } }}
    onChange={(e) => set('motionMinSeconds', (e.target as HTMLInputElement).valueAsNumber)}
  />
  )
}

function renderReminderField(form: BabyMonitorFormState, set: FormSetter, reminderMinutesError: string | undefined) {
  return (
  <TextField
    size="small"
    type="number"
    label="Remind every (min)"
    value={numberFieldValue(form.reminderMinutes)}
    error={Boolean(reminderMinutesError)}
    helperText={reminderMinutesError}
    slotProps={{ htmlInput: { min: REMINDER_MINUTES_RANGE.min, max: REMINDER_MINUTES_RANGE.max, step: 1 } }}
    onChange={(e) => set('reminderMinutes', (e.target as HTMLInputElement).valueAsNumber)}
  />
  )
}

function renderCameraAlerts(showCameraRemovedAlert: boolean, cameraReplaced: boolean) {
  return (
    <>
      {showCameraRemovedAlert ? (
        <Alert severity="warning">This profile's camera was removed — choose another camera.</Alert>
      ) : null}
      {cameraReplaced ? (
        <Alert severity="warning">The camera was replaced — choose another camera to save this profile.</Alert>
      ) : null}
    </>
  )
}

interface CameraFieldContext {
  cameraId: string
  cameras: Array<{ id: string; friendlyName: string }>
  cameraReplaced: boolean
  cameraNotInList: boolean
  cameraError: string | undefined
  set: FormSetter
}

function renderCameraField(context: CameraFieldContext) {
  const { cameraId, cameras, cameraReplaced, cameraNotInList, cameraError, set } = context
  return (
    <FormControl fullWidth size="small" required error={Boolean(cameraError)}>
      <InputLabel id="baby-monitor-camera-label">Camera</InputLabel>
      <Select
        labelId="baby-monitor-camera-label"
        label="Camera"
        value={cameraId}
        onChange={(e) => set('cameraDeviceId', e.target.value)}
      >
        {cameras.map((camera) => (
          <MenuItem key={camera.id} value={camera.id}>{camera.friendlyName}</MenuItem>
        ))}
        {cameraReplaced ? (
          <MenuItem value={cameraId} disabled>Current camera (replaced)</MenuItem>
        ) : null}
        {cameraNotInList ? (
          <MenuItem value={cameraId} disabled>Current camera (not visible to you)</MenuItem>
        ) : null}
      </Select>
      {cameraError ? <FormHelperText>{cameraError}</FormHelperText> : null}
    </FormControl>
  )
}

interface MemberFieldContext {
  memberRows: MemberRow[]
  selectedUserIds: string[]
  toggleMember: (userId: string, checked: boolean) => void
  memberUserIdsError: string | undefined
  candidatesQuery: { isError: boolean; error: unknown }
}

function renderMemberField(context: MemberFieldContext) {
  const { memberRows, selectedUserIds, toggleMember, memberUserIdsError, candidatesQuery } = context
  return (
    <FormControl component="fieldset" error={Boolean(memberUserIdsError)}>
      <FormLabel component="legend">Who can start this monitor</FormLabel>
      <FormGroup>
        {memberRows.map((row) => renderMemberRow(row, selectedUserIds.includes(row.userId), toggleMember))}
      </FormGroup>
      {memberUserIdsError ? <FormHelperText>{memberUserIdsError}</FormHelperText> : null}
      {candidatesQuery.isError ? (
        <FormHelperText error>
          {candidatesQuery.error instanceof Error ? candidatesQuery.error.message : 'Could not load candidates.'}
        </FormHelperText>
      ) : null}
    </FormControl>
  )
}

function withMemberToggled(memberUserIds: string[], userId: string, checked: boolean): string[] {
  return checked ? [...memberUserIds, userId] : memberUserIds.filter((id) => id !== userId)
}

function motionMinSecondsOutOfRange(seconds: number): boolean {
  return Number.isNaN(seconds)
    || seconds < MOTION_MIN_SECONDS_RANGE.min
    || seconds > MOTION_MIN_SECONDS_RANGE.max
}

function parsedIssues(parsed: ReturnType<typeof babyMonitorProfileRequestSchema.safeParse>): Issue[] {
  return parsed.success ? [] : parsed.error.issues
}

function enteredNameError(name: string, issues: Issue[]): string | undefined {
  return name.trim() !== '' ? nameIssueMessage(issueAt(issues, ['name'])) : undefined
}

function enteredCameraError(cameraId: string, issues: Issue[]): string | undefined {
  return cameraId !== '' ? issueAt(issues, ['cameraDeviceId'])?.message : undefined
}

function isCameraHidden(
  devicesLoaded: boolean,
  cameraId: string,
  cameraReplaced: boolean,
  cameras: Array<{ id: string }>,
): boolean {
  return devicesLoaded && cameraId !== '' && !cameraReplaced && !cameras.some((camera) => camera.id === cameraId)
}

function buildMemberRows(
  cameraReplaced: boolean,
  candidatesLoaded: boolean,
  candidates: BabyMonitorCandidate[],
  knownMembers: Props['knownMembers'],
): MemberRow[] {
  if (cameraReplaced) return knownMembers.map((member) => ({ ...member, inactive: false }))
  if (!candidatesLoaded) return []
  return [
    ...candidates.map((candidate) => ({
      userId: candidate.userId,
      displayName: candidate.displayName,
      inactive: false,
      access: candidate.cameraAccess,
    })),
    ...knownMembers
      .filter((member) => !candidates.some((candidate) => candidate.userId === member.userId))
      .map((member) => ({ ...member, inactive: true })),
  ]
}

function renderCameraListStatus(isPending: boolean, isError: boolean, error: unknown, cameraCount: number) {
  if (isPending) return <Typography variant="body2" color="textSecondary">Loading cameras…</Typography>
  if (isError) {
    return (
      <Typography variant="body2" color="errorText">
        {error instanceof Error ? error.message : 'Could not load cameras.'}
      </Typography>
    )
  }
  if (cameraCount === 0) return <Typography variant="body2" color="textSecondary">No cameras you can view.</Typography>
  return null
}

function renderMemberRow(row: MemberRow, checked: boolean, toggleMember: (userId: string, checked: boolean) => void) {
  const caption = row.inactive ? '(inactive)' : accessCaption(row)
  return (
    <FormControlLabel
      key={row.userId}
      control={
        <Checkbox
          checked={checked}
          onChange={(e) => toggleMember(row.userId, e.target.checked)}
        />
      }
      label={
        <Stack>
          <Typography component="span" variant="body2">{row.displayName}</Typography>
          {caption ? (
            <Typography component="span" variant="caption" color="textSecondary">
              {caption}
            </Typography>
          ) : null}
        </Stack>
      }
    />
  )
}

function blindMemberMessage(member: { displayName: string; cameraAccess: string }): string {
  return member.cameraAccess === 'none'
    ? `${member.displayName} cannot see this camera, so the monitor will not appear on their phone.`
    : `${member.displayName} can see this camera only at certain times.`
}

export function BabyMonitorProfileDialog({
  title,
  profileId,
  initial,
  knownMembers,
  cameraRemoved = false,
  saving,
  error,
  onCancel,
  onSave,
}: Props) {
  const [form, setForm] = useState(initial)
  const set = <K extends keyof BabyMonitorFormState>(key: K, value: BabyMonitorFormState[K]) =>
    setForm((current) => ({ ...current, [key]: value }))

  const devicesQuery = useQuery({
    queryKey: queryKeys.logicalDevices.list({ pageSize: 500, deviceType: 'Camera' }),
    queryFn: () => apiClient.logicalDevices.list({ pageSize: 500, deviceType: 'Camera' }),
  })
  const listedCameras = devicesQuery.data?.items ?? []
  const cameras = listedCameras.filter((camera) => !camera.retiredAtUtc)
  const cameraId = form.cameraDeviceId
  const cameraReplaced = listedCameras.some((camera) => camera.id === cameraId && Boolean(camera.retiredAtUtc))
  const cameraKnown = !devicesQuery.isPending && !cameraReplaced
  const cameraNotInList = isCameraHidden(devicesQuery.isSuccess, cameraId, cameraReplaced, cameras)
  const candidatesQuery = useQuery({
    queryKey: queryKeys.babyMonitorCandidates(cameraId),
    queryFn: ({ signal }) => apiClient.babyMonitor.candidates(cameraId, signal),
    enabled: cameraId !== '' && cameraKnown,
  })
  const soundClassesQuery = useQuery({
    queryKey: queryKeys.babyMonitorSoundClasses(cameraId),
    queryFn: ({ signal }) => apiClient.babyMonitor.soundClasses(cameraId, signal),
    enabled: cameraId !== '' && cameraKnown,
  })
  const soundOptions = useMemo(
    () => [...new Set([...COMMON_SOUND_CLASSES, ...(soundClassesQuery.data ?? [])])],
    [soundClassesQuery.data],
  )
  const candidates = candidatesQuery.data ?? []
  const memberRows = buildMemberRows(cameraReplaced, candidatesQuery.isSuccess, candidates, knownMembers)
  const blindMembers = candidates.filter(
    (candidate) => form.memberUserIds.includes(candidate.userId) && candidate.cameraAccess !== 'full',
  )
  const showCameraRemovedAlert = cameraRemoved && cameraId === ''

  const parsed = babyMonitorProfileRequestSchema.safeParse(requestFromForm(form))
  const issues = parsedIssues(parsed)
  const nameError = enteredNameError(form.name, issues)
  const cameraError = enteredCameraError(cameraId, issues)
  const soundClassesError = soundClassesIssueMessage(issues)
  const motionMinSecondsError = numericIssueMessage(issueAt(issues, ['motionMinSeconds']), MOTION_MIN_SECONDS_RANGE)
  const quietMinutesError = numericIssueMessage(issueAt(issues, ['quietMinutes']), QUIET_MINUTES_RANGE)
  const reminderMinutesError = numericIssueMessage(issueAt(issues, ['reminderMinutes']), REMINDER_MINUTES_RANGE)
  const overrideCountError = numericIssueMessage(issueAt(issues, ['soundOverride', 'count']), OVERRIDE_COUNT_RANGE)
  const overrideWindowSecondsError = numericIssueMessage(
    issueAt(issues, ['soundOverride', 'windowSeconds']),
    OVERRIDE_WINDOW_SECONDS_RANGE,
  )
  const overrideMinConfidenceError = numericIssueMessage(
    issueAt(issues, ['soundOverride', 'minConfidence']),
    OVERRIDE_MIN_CONFIDENCE_RANGE,
  )
  const advancedErrors = { overrideCountError, overrideWindowSecondsError, overrideMinConfidenceError }
  const memberUserIdsError = issueAt(issues, ['memberUserIds'])?.message
  const valid = parsed.success && reactsToSomething(form) && !cameraReplaced

  const decimalGuard = useDecimalGuard()

  function toggleMember(userId: string, checked: boolean) {
    set('memberUserIds', withMemberToggled(form.memberUserIds, userId, checked))
  }

  function setMotionEnabled(checked: boolean) {
    const outOfRange = motionMinSecondsOutOfRange(form.motionMinSeconds)
    setForm((current) => ({
      ...current,
      motionEnabled: checked,
      motionMinSeconds: !checked && outOfRange ? DEFAULT_MOTION_MIN_SECONDS : current.motionMinSeconds,
    }))
  }

  return (
    <Dialog open onClose={saving ? undefined : onCancel} fullWidth maxWidth="sm">
      <DialogTitle>{title}</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {profileId ? <FindingList source={{ objectType: 'babymonitor', objectId: profileId }} headingLevel={3} hideWhenEmpty /> : null}
            <TextField
              label="Name"
              size="small"
              value={form.name}
              onChange={(e) => set('name', e.target.value)}
              required
              error={Boolean(nameError)}
              helperText={nameError}
              slotProps={{ htmlInput: { maxLength: 100 } }}
            />
            {renderCameraAlerts(showCameraRemovedAlert, cameraReplaced)}
            {renderCameraField({ cameraId, cameras, cameraReplaced, cameraNotInList, cameraError, set })}
            {renderCameraListStatus(devicesQuery.isPending, devicesQuery.isError, devicesQuery.error, cameras.length)}
            <Autocomplete
              multiple
              freeSolo
              autoSelect
              options={soundOptions}
              value={form.soundClasses}
              onChange={(_, value) => set('soundClasses', value.map((v) => v.trim()).filter((v) => v !== ''))}
              renderInput={(params) => (
                <TextField
                  {...params}
                  size="small"
                  label="React to sounds"
                  error={Boolean(soundClassesError)}
                  helperText={soundClassesError ?? 'Sound classes the camera reports, e.g. crying.'}
                />
              )}
            />
            <FormControl fullWidth size="small">
              <InputLabel id="baby-monitor-sensitivity-label">Sound sensitivity</InputLabel>
              <Select
                labelId="baby-monitor-sensitivity-label"
                label="Sound sensitivity"
                value={form.soundSensitivity}
                onChange={(e) => set('soundSensitivity', e.target.value as BabyMonitorFormState['soundSensitivity'])}
              >
                <MenuItem value="low">Low — sustained sound only</MenuItem>
                <MenuItem value="medium">Medium</MenuItem>
                <MenuItem value="high">High — a single detection</MenuItem>
              </Select>
            </FormControl>
            <FormControlLabel
              control={<Switch checked={form.advanced} onChange={(e) => set('advanced', e.target.checked)} />}
              label="Advanced sound thresholds"
            />
            {form.advanced ? renderAdvancedThresholds(form, set, advancedErrors) : null}
            <FormControlLabel
              control={<Switch checked={form.motionEnabled} onChange={(e) => setMotionEnabled(e.target.checked)} />}
              label="React to sustained motion"
            />
            {form.motionEnabled ? renderMotionField(form, set, motionMinSecondsError) : null}
            <TextField
              size="small"
              type="number"
              label="Episode ends after quiet (min)"
              value={numberFieldValue(form.quietMinutes)}
              error={Boolean(quietMinutesError)}
              helperText={quietMinutesError}
              slotProps={{ htmlInput: { min: QUIET_MINUTES_RANGE.min, max: QUIET_MINUTES_RANGE.max, step: 1 } }}
              onChange={(e) => set('quietMinutes', (e.target as HTMLInputElement).valueAsNumber)}
            />
            <FormControlLabel
              control={<Switch checked={form.reminderEnabled} onChange={(e) => set('reminderEnabled', e.target.checked)} />}
              label="Remind during a long episode"
            />
            {form.reminderEnabled ? renderReminderField(form, set, reminderMinutesError) : null}
            {renderMemberField({ memberRows, selectedUserIds: form.memberUserIds, toggleMember, memberUserIdsError, candidatesQuery })}
            {blindMembers.map((member) => (
              <Alert key={member.userId} severity="warning">
                {blindMemberMessage(member)}
              </Alert>
            ))}
            {!reactsToSomething(form) ? (
              <Alert severity="info">Choose at least one sound or turn on motion.</Alert>
            ) : null}
            <Typography variant="body2" color="textSecondary">
              Alerts depend on what the camera reports: a camera that stops reporting sounds looks the same as a quiet
              room. This is not a medical device.
            </Typography>
            {error ? <Alert severity="error">{error}</Alert> : null}
          </Stack>
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onCancel} disabled={saving}>Cancel</Button>
        <Button variant="contained" disabled={!valid || decimalGuard.blocked || saving} onClick={() => onSave(requestFromForm(form))}>
          {saving ? 'Saving…' : 'Save'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
