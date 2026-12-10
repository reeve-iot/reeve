import { expect, type APIRequestContext } from '@playwright/test'

export interface ServerLogEntry {
  timestampUtc: string
  level: string
  message: string
  exception: string | null
  properties: Record<string, string | null>
}

export interface ServerLogDump {
  lines: ServerLogEntry[]
  truncated: boolean
}

export interface FetchServerLogsOptions {
  since?: Date
  maxLines?: number
}

export async function fetchServerLogs(
  api: APIRequestContext,
  opts: FetchServerLogsOptions = {},
): Promise<ServerLogDump> {
  const params = new URLSearchParams()
  if (opts.since !== undefined) {
    params.set('since', opts.since.toISOString())
  }
  if (opts.maxLines !== undefined) {
    params.set('maxLines', String(opts.maxLines))
  }
  const query = params.toString()
  const querySuffix = query.length > 0 ? `?${query}` : ''
  const path = `/api/admin/diagnostics/logs${querySuffix}`

  const response = await api.get(path)
  await expect(response, `fetch server logs from ${path}`).toBeOK()
  return (await response.json()) as ServerLogDump
}

export function grepServerLogs(dump: ServerLogDump, needle: string): ServerLogEntry[] {
  return dump.lines.filter((entry) => {
    if (entry.message.includes(needle)) {
      return true
    }
    for (const value of Object.values(entry.properties)) {
      if (value?.includes(needle)) {
        return true
      }
    }
    return false
  })
}
