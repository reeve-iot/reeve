const SUPERVISOR_STATE_LABELS: Record<string, string> = {
  Starting: 'Starting',
  Running: 'Running',
  Stopping: 'Stopping',
  BackingOff: 'Backing off',
  Refused: 'Refused',
  Unknown: 'Outcome unknown',
  PoolUnreachable: 'Pool unreachable',
}

export function supervisorStateLabel(state: string): string {
  return SUPERVISOR_STATE_LABELS[state] ?? state
}
