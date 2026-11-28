import { formatNumber } from '../../../lib/formatNumber'

const BINARY_COVER_CLASSES: ReadonlySet<string> = new Set(['garage', 'gate'])

export interface CoverPositionWording {
  position: number | null
  positionUnit: string
  deviceClass: string | null
}

export function isBinaryCover(deviceClass: string | null, hasPosition: boolean): boolean {
  return (deviceClass !== null && BINARY_COVER_CLASSES.has(deviceClass)) || !hasPosition
}

export function describeCoverPosition({ position, positionUnit, deviceClass }: CoverPositionWording): string | null {
  if (position === null) return null
  if (isBinaryCover(deviceClass, true)) {
    return position > 0 ? 'Open' : 'Closed'
  }
  return `${formatNumber(position, positionUnit)} open`
}

export type CoverMotion = 'Opening' | 'Closing' | 'Moving'

export interface CoverFacts extends CoverPositionWording {
  state: string | null
  moving: boolean | null
}

export interface CoverStatus {
  motion: CoverMotion | null
  openness: string | null
}

export function describeCoverStatus(facts: CoverFacts): CoverStatus {
  const motion = describeCoverMotion(facts.state, facts.moving)
  const reported = describeCoverPosition(facts)
  if (reported !== null) return { motion, openness: reported }
  return { motion, openness: motion === null ? echoedOpenness(facts.state) : null }
}

function echoedOpenness(state: string | null): string | null {
  if (state === 'open') return 'Open'
  if (state === 'close') return 'Closed'
  return null
}

function describeCoverMotion(state: string | null, moving: boolean | null): CoverMotion | null {
  if (state === 'opening' || (moving === true && state === 'open')) return 'Opening'
  if (state === 'closing' || (moving === true && state === 'close')) return 'Closing'
  return moving === true ? 'Moving' : null
}
