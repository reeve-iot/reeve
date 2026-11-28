import type { createMemoryRouter } from 'react-router-dom'

type DataRouter = ReturnType<typeof createMemoryRouter>

const live = new Set<DataRouter>()

export function trackRouter<T extends DataRouter>(router: T): T {
  live.add(router)
  return router
}

export function disposeTrackedRouters() {
  for (const router of live) router.dispose()
  live.clear()
}
