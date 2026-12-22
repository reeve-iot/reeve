import { z } from 'zod'

const REMEMBERED_IDS = 200

const notificationCursorSchema = z.object({
  latestId: z.number().int().optional(),
  seenIds: z.array(z.number().int()),
})
export type NotificationCursor = z.infer<typeof notificationCursorSchema>

export function notificationCursorKey(userId: string): string {
  return `reeve.notifications.cursor.${userId}`
}

export function readNotificationCursor(userId: string): NotificationCursor {
  try {
    return notificationCursorSchema.parse(JSON.parse(window.localStorage.getItem(notificationCursorKey(userId)) ?? ''))
  } catch {
    return { seenIds: [] }
  }
}

function write(userId: string, cursor: NotificationCursor): void {
  try {
    window.localStorage.setItem(notificationCursorKey(userId), JSON.stringify(cursor))
  } catch {
  }
}

export function moveNotificationCursor(userId: string, latestId: number): void {
  write(userId, { ...readNotificationCursor(userId), latestId })
}

export function rememberSeenNotification(userId: string, id: number): void {
  const cursor = readNotificationCursor(userId)
  write(userId, { ...cursor, seenIds: [...cursor.seenIds, id].slice(-REMEMBERED_IDS) })
}

export function clearNotificationCursor(userId: string): void {
  try {
    window.localStorage.removeItem(notificationCursorKey(userId))
  } catch {
  }
}
