import { expect, request as playwrightRequest, test } from '@playwright/test'
import { spawn } from 'node:child_process'
import { API_BASE_URL, RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext, waitFor } from '../support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from '../support/virtual-devices'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { expectVirtualDeviceState } from '../support/functional-fixtures'

interface AuditEntry {
  id: string
  userId: string | null
  userDisplayName?: string | null
  eventType: string
  scope: string
  description: string
  metadataJson: string | null
  createdAtUtc: string
}

interface PaginatedAuditEntries {
  entries: AuditEntry[]
}

test.describe('Suite 14: Audit Log Readability and CSV Export', () => {
  test.beforeEach(async () => {
    const api = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      ignoreHTTPSErrors: true,
      extraHTTPHeaders: { 'content-type': 'application/json' },
    })
    await resetDatabase(api, { reauthenticate: false })
    await api.dispose()
  })

  test('renders readable audit rows and exports CSV with generated device command event', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-audit`

    try {
      const pluginId = await ensureVirtualDevicesPlugin(api, { awaitFreshSession: true })
      await resetVirtualDevices(virtual)
      const sourceId = `e2e-audit-light-${suffix}`
      const friendlyName = `Audit Light ${suffix}`
      await createVirtualLight(virtual, sourceId, friendlyName)
      await resyncVirtualDevices(api, pluginId)
      const device = await waitForDeviceBySourceId(api, sourceId)

      await expect(
        await api.post(`/api/devices/${device.id}/canonical-commands`, {
          data: {
            deviceType: 'Light',
            values: [
              { key: 'light.isOn', kind: 'Toggle', boolValue: true },
              { key: 'light.brightness', kind: 'Number', numberValue: 72 },
            ],
          },
        }),
        'send device command',
      ).toBeOK()

      await expectVirtualDeviceState(virtual, sourceId, { on: true, brightness: 72 })

      const generatedAudit = await waitFor(
        'device command audit entry',
        async () => {
          const auditPage = await json<PaginatedAuditEntries>(
            await api.get('/api/admin/audit?actionPrefix=device.command&page=1&pageSize=100'),
            'get device command audit entries',
          )
          return auditPage.entries.find(
            (entry) => entry.eventType === 'device.command.send' && entry.description.includes(device.id),
          )
        },
        20_000,
        500,
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/audit')
      await expect(page.getByRole('heading', { name: 'Audit Log' })).toBeVisible()
      await expect(page.getByRole('columnheader', { name: 'Timestamp' })).toBeVisible()
      await expect(page.getByRole('columnheader', { name: 'Event type' })).toBeVisible()
      await expect(page.getByRole('columnheader', { name: 'Scope' })).toBeVisible()
      await expect(page.getByRole('columnheader', { name: 'Description' })).toBeVisible()
      await expect(page.getByRole('columnheader', { name: 'User', exact: true })).toBeVisible()

      await page.getByLabel('Action').fill('device.command')
      await page.getByRole('button', { name: 'Apply' }).click()

      const auditRow = page.getByRole('row').filter({ hasText: generatedAudit.description }).first()
      await expect(auditRow).toBeVisible()
      await expect(auditRow).toContainText(generatedAudit.eventType)
      await expect(auditRow).toContainText(generatedAudit.scope)
      await expect(auditRow).toContainText(generatedAudit.description)
      await expect(auditRow).toContainText(generatedAudit.userDisplayName || generatedAudit.userId || 'System')

      const exportResponsePromise = page.waitForResponse(
        (response) =>
          response.url().includes('/api/admin/audit/export.csv')
          && response.request().method() === 'GET',
      )
      await page.getByRole('button', { name: 'Export CSV' }).click()
      const exportResponse = await exportResponsePromise
      expect(exportResponse.ok(), `CSV export failed: ${exportResponse.status()}`).toBe(true)
      const state = await api.storageState()
      const cookieHeader = state.cookies.map((cookie) => `${cookie.name}=${cookie.value}`).join('; ')
      const csvText = await fetchAuditCsvWithCurl(cookieHeader)
      const csvRows = parseCsv(csvText)
      expect(csvRows.length).toBeGreaterThan(1)

      const header = csvRows[0] ?? []
      const headerSet = new Set(header)
      expect(headerSet).toEqual(
        new Set(['Id', 'UserId', 'EventType', 'Scope', 'Description', 'Metadata', 'CreatedAtUtc', 'UserDisplayName']),
      )

      const dataRows = csvRows.slice(1)
      const matchingCsvRow = dataRows
        .map((row) => toRecord(header, row))
        .find((row) => row.Id === generatedAudit.id)

      expect(matchingCsvRow, `CSV is missing audit entry ${generatedAudit.id}`).toBeTruthy()
      expect(matchingCsvRow!.EventType).toBe(generatedAudit.eventType)
      expect(matchingCsvRow!.Scope).toBe(generatedAudit.scope)
      expect(matchingCsvRow!.Description).toBe(generatedAudit.description)
      expect(normalizeTimestampPrecision(matchingCsvRow!.CreatedAtUtc)).toBe(
        normalizeTimestampPrecision(generatedAudit.createdAtUtc),
      )
      expect(matchingCsvRow!.UserId).toBe(generatedAudit.userId ?? '')
      expect(matchingCsvRow!.Metadata).toBe(generatedAudit.metadataJson ?? '')
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})

function toRecord(header: string[], row: string[]) {
  const record: Record<string, string> = {}
  for (let index = 0; index < header.length; index += 1) {
    record[header[index]] = row[index] ?? ''
  }
  return record
}

function parseCsv(csvText: string) {
  const rows: string[][] = []
  let row: string[] = []
  let value = ''
  let inQuotes = false

  for (let index = 0; index < csvText.length; index += 1) {
    const char = csvText[index]
    const nextChar = csvText[index + 1]

    if (char === '"') {
      if (inQuotes && nextChar === '"') {
        value += '"'
        index += 1
      } else {
        inQuotes = !inQuotes
      }
      continue
    }

    if (!inQuotes && char === ',') {
      row.push(value)
      value = ''
      continue
    }

    if (!inQuotes && (char === '\n' || char === '\r')) {
      if (char === '\r' && nextChar === '\n') {
        index += 1
      }
      row.push(value)
      rows.push(row)
      row = []
      value = ''
      continue
    }

    value += char
  }

  if (value.length > 0 || row.length > 0) {
    row.push(value)
    rows.push(row)
  }

  if (rows.length > 0) {
    const last = rows[rows.length - 1]
    if (last.length === 1 && last[0] === '') {
      rows.pop()
    }
  }

  return rows
}

function fetchAuditCsvWithCurl(cookieHeader: string): Promise<string> {
  return new Promise((resolve, reject) => {
    const command = spawn(
      'curl',
      ['--silent', '--show-error', '--cookie', cookieHeader, `${API_BASE_URL}/api/admin/audit/export.csv?actionPrefix=device.command`],
      { stdio: ['ignore', 'pipe', 'pipe'] },
    )

    let stdout = ''
    let stderr = ''
    command.stdout.on('data', (chunk: Buffer) => { stdout += chunk.toString('utf-8') })
    command.stderr.on('data', (chunk: Buffer) => { stderr += chunk.toString('utf-8') })
    command.on('error', reject)
    command.on('close', (exitCode) => {
      const hasHeader = stdout.includes('Id,UserId,EventType,Scope,Description,Metadata,CreatedAtUtc')
      if (hasHeader) {
        resolve(stdout)
        return
      }

      reject(new Error(`curl failed (code ${exitCode ?? 'unknown'}): ${stderr || 'no stderr output'}`))
    })
  })
}

function normalizeTimestampPrecision(value: string) {
  return value
    .replace(/(\.\d*?)0+(?=[+-]\d\d:\d\d$)/, '$1')
    .replace(/\.(?=[+-]\d\d:\d\d$)/, '')
}
