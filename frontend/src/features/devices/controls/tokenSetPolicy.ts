function unadvertised(offered: readonly string[] | null | undefined): offered is null | undefined {
  return offered === null || offered === undefined
}

export function parseTokenSetValue(value: string | null | undefined): string[] | null {
  if (typeof value !== 'string' || value.trim() === '') return null
  try {
    const parsed: unknown = JSON.parse(value)
    return Array.isArray(parsed) ? parsed.filter((t): t is string => typeof t === 'string') : null
  } catch {
    return null
  }
}

export function staleTokens(
  chosen: readonly string[],
  offered: readonly string[] | null | undefined,
): string[] {
  return unadvertised(offered) ? [] : chosen.filter((token) => !offered.includes(token))
}

export function tokenChips(
  chosen: readonly string[],
  offered: readonly string[] | null | undefined,
): string[] {
  return unadvertised(offered) ? [...chosen] : [...offered, ...staleTokens(chosen, offered)]
}

export function sendableTokens(
  next: readonly string[],
  offered: readonly string[] | null | undefined,
): string[] | null {
  if (unadvertised(offered)) return [...next]
  const kept = next.filter((token) => offered.includes(token))
  return next.length > 0 && kept.length === 0 ? null : kept
}

export function tokenTestId(token: string): string {
  return token
    .normalize('NFD')
    .replace(/[̀-ͯ]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '')
}
