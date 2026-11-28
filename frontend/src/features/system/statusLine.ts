import type { AlertSeverity } from '../../contracts/alertContracts'
import { boxTitleOrId } from './boxCatalog'

export interface ParsedStatusLine {
  clear: boolean
  headline: string
  split: string | null
  incomplete: string | null
  worst: AlertSeverity | null
}

const SPLIT_SEVERITY: ReadonlyArray<readonly [RegExp, AlertSeverity]> = [
  [/\bcritical\b/, 'Critical'], [/\berrors?\b/, 'Error'], [/\bwarnings?\b/, 'Warning'],
]

export function parseStatusLine(line: string): ParsedStatusLine {
  const [main = '', ...rest] = line.split(' · ')
  const separator = main.indexOf(': ')
  const headline = separator === -1 ? main : main.slice(0, separator)
  const split = separator === -1 ? null : main.slice(separator + 2)
  const raw = rest.find((part) => part.startsWith('status incomplete')) ?? null
  const incompleteHead = 'status incomplete: '
  const incomplete = raw?.startsWith(incompleteHead)
    ? incompleteHead + raw.slice(incompleteHead.length).split(', ').map(boxTitleOrId).join(', ')
    : raw
  const worst = split === null ? null : SPLIT_SEVERITY.find(([word]) => word.test(split))?.[1] ?? null
  return { clear: headline === 'All clear', headline, split, incomplete, worst }
}
