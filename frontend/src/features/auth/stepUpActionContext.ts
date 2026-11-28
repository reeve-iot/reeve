export function matchesStepUpActionContext(left: Record<string, string> | undefined, right: Record<string, string> | undefined) {
  return JSON.stringify(left ?? null) === JSON.stringify(right ?? null)
}
