export function parseAllowlistPatterns(value: string): string[] {
  const seen = new Set<string>()
  const result: string[] = []
  for (const token of value.split(/[\s,]+/)) {
    const entry = token.trim()
    if (entry.length > 0 && !seen.has(entry)) {
      seen.add(entry)
      result.push(entry)
    }
  }
  return result
}
