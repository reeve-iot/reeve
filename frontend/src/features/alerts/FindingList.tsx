import { createElement } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import { Alert as MuiAlert, Link, Stack, Typography } from '@mui/material'
import type { DeviceModelFinding, FindingObjectType } from '../../contracts/alertContracts'
import { FINDING_OBJECT_LABELS, findingEditorRoute } from './findingLinks'
import type { FindingSource } from './useModelFindings'
import { useCanViewModelFindings, useModelFindings } from './useModelFindings'

export type { FindingSource } from './useModelFindings'

const TOUCH_TARGET = 44
const TOUCH_AREA = { content: '""', position: 'absolute', left: 0, right: 0, top: '50%', height: '100%', minHeight: TOUCH_TARGET, transform: 'translateY(-50%)' } as const
const SEVERITY_ORDER = ['Error', 'Warning']
const TYPE_ORDER = ['device', 'automation', 'scene', 'workflow', 'babymonitor', 'utility-meter']

function group(findings: readonly DeviceModelFinding[]) {
  const groups = new Map<string, DeviceModelFinding[]>()
  for (const finding of findings) {
    const key = `${finding.severity}\u0000${finding.objectType}`
    groups.set(key, [...(groups.get(key) ?? []), finding])
  }
  const rank = (key: string) => {
    const [severity, type] = key.split('\u0000')
    return SEVERITY_ORDER.indexOf(severity) * TYPE_ORDER.length + TYPE_ORDER.indexOf(type)
  }
  return [...groups.entries()].sort(([a], [b]) => rank(a) - rank(b))
}

export type OpenEditor = { objectType: FindingObjectType; objectId: string }

function FindingOwner({ finding, open }: { finding: DeviceModelFinding; open: OpenEditor | null }) {
  if (!finding.objectName) return <span>{FINDING_OBJECT_LABELS[finding.objectType]} (removed)</span>
  if (open?.objectType === finding.objectType && open.objectId === finding.objectId) return <strong>{finding.objectName}</strong>
  return (
    <Link component={RouterLink} to={findingEditorRoute(finding)} underline="always"
      sx={{ fontWeight: 600, position: 'relative', overflowWrap: 'anywhere', '&::after': TOUCH_AREA }}>
      {finding.objectName}
    </Link>
  )
}

export function FindingGroups({ findings, headingLevel = 3, open }: {
  findings: readonly DeviceModelFinding[]
  headingLevel?: 2 | 3 | 4 | 5 | 6
  open: OpenEditor | null
}) {
  return (
    <>
      {group(findings).map(([key, items]) => {
        const [severity, type] = key.split('\u0000')
        return (
          <section key={key}>
            {createElement(`h${headingLevel}`, null, `${severity} · ${FINDING_OBJECT_LABELS[type as FindingObjectType] ?? type}`)}
            <ul>
              {items.map((finding) => (
                <li key={finding.id}>
                  <FindingOwner finding={finding} open={open} />{': '}<span>{finding.message}</span>
                </li>
              ))}
            </ul>
          </section>
        )
      })}
    </>
  )
}

export function FindingList({ source, headingLevel = 3, openEditor, hideWhenEmpty = false }: {
  source: FindingSource
  headingLevel?: 2 | 3 | 4 | 5 | 6
  openEditor?: OpenEditor
  hideWhenEmpty?: boolean
}) {
  const canView = useCanViewModelFindings()
  const query = useModelFindings(source)
  if (!canView) return null
  const groups = group(query.data ?? [])
  if (hideWhenEmpty && !query.isError && groups.length === 0) return null
  const open = openEditor ?? ('objectType' in source ? { objectType: source.objectType, objectId: source.objectId } : null)
  return (
    <Stack component="section" aria-label="Model findings" spacing={1}>
      {query.isError ? <MuiAlert severity="error">Findings could not be loaded.</MuiAlert>
        : query.isPending ? <Typography role="status">Loading findings…</Typography>
        : groups.length === 0 ? <Typography>No findings</Typography>
        : <FindingGroups findings={query.data ?? []} headingLevel={headingLevel} open={open} />}
    </Stack>
  )
}
