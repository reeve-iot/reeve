import { expect, test } from '@playwright/test'
import { ADMIN_PASSWORD, RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'

interface RoomResponse {
  id: string
  name: string
  sortOrder: number
  icon: string | null
  deviceCount: number
}

async function listRooms(api: Awaited<ReturnType<typeof newApiContext>>) {
  return json<RoomResponse[]>(await api.get('/api/rooms'), 'list rooms')
}

test.describe('Household admin · Rooms', () => {
  test.skip(!ADMIN_PASSWORD, 'Set E2E_ADMIN_PASSWORD to run household admin e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('admin adds a new room through the add-room row and it appears in the rooms list and API', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-hh-create`
    const roomName = `Living Room ${suffix}`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/household')

      await expect(page.getByRole('heading', { level: 1, name: 'Household' })).toBeVisible()

      await page.getByLabel('Room name').fill(roomName)
      await page.getByRole('button', { name: 'Icon for the new room' }).click()
      await page.getByRole('button', { name: 'Living room', exact: true }).click()
      await page.getByRole('button', { name: 'Add room' }).click()

      await expect(page.getByRole('listitem').filter({ hasText: roomName })).toBeVisible({ timeout: 10_000 })

      let created: RoomResponse | undefined
      const oracleDeadline = Date.now() + 10_000
      while (Date.now() < oracleDeadline) {
        const rooms = await listRooms(api)
        created = rooms.find((room) => room.name === roomName)
        if (created) break
        await page.waitForTimeout(250)
      }
      expect(created, `room "${roomName}" should be persisted`).toBeDefined()
      expect(created!.icon).toBe('living-room')
      expect(created!.sortOrder).toBeGreaterThan(0)
    } finally {
      await api.dispose()
    }
  })

  test('admin renames a room inline, changes its icon, and both persist to the API', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-hh-rename`
    const originalName = `Kitchen ${suffix}`
    const renamedName = `Renamed Kitchen ${suffix}`

    try {
      const created = await json<RoomResponse>(
        await api.post('/api/rooms', {
          data: { name: originalName, sortOrder: 100, icon: '\u{1F373}' },
        }),
        'seed room',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/household')

      await expect(page.getByRole('listitem').filter({ hasText: originalName })).toBeVisible({ timeout: 10_000 })
      await page.getByRole('button', { name: `Rename ${originalName}` }).click()
      const nameField = page.getByRole('textbox', { name: `New name for ${originalName}` })
      await nameField.fill(renamedName)
      await nameField.press('Enter')

      await expect.poll(
        async () => (await listRooms(api)).find((room) => room.id === created.id)?.name ?? null,
        { timeout: 10_000 },
      ).toBe(renamedName)

      await page.getByRole('button', { name: `Change icon of ${renamedName}` }).click()
      await page.getByRole('button', { name: 'Garage', exact: true }).click()

      await expect.poll(
        async () => (await listRooms(api)).find((room) => room.id === created.id)?.icon ?? null,
        { timeout: 10_000 },
      ).toBe('garage')
    } finally {
      await api.dispose()
    }
  })

  test('admin reorders rooms via up/down arrows and the new sortOrder persists', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-hh-order`
    const firstName = `Alpha ${suffix}`
    const secondName = `Bravo ${suffix}`

    try {
      const alpha = await json<RoomResponse>(
        await api.post('/api/rooms', { data: { name: firstName, sortOrder: 100, icon: null } }),
        'seed alpha',
      )
      const bravo = await json<RoomResponse>(
        await api.post('/api/rooms', { data: { name: secondName, sortOrder: 200, icon: null } }),
        'seed bravo',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/household')

      await expect(page.getByRole('listitem').filter({ hasText: firstName })).toBeVisible({ timeout: 10_000 })
      await expect(page.getByRole('listitem').filter({ hasText: secondName })).toBeVisible()

      await page.getByRole('button', { name: `Move ${secondName} up` }).click()

      await expect.poll(
        async () => {
          const rooms = await listRooms(api)
          const a = rooms.find((room) => room.id === alpha.id)
          const b = rooms.find((room) => room.id === bravo.id)
          if (!a || !b) return null
          return b.sortOrder < a.sortOrder
        },
        { timeout: 10_000 },
      ).toBe(true)
    } finally {
      await api.dispose()
    }
  })
})
