const RELOAD_FLAG = 'reeve.preloadErrorReload'
const RELOAD_WINDOW_MS = 30_000

export function reloadOnPreloadError(
  target: Pick<Window, 'addEventListener'> = window,
  reload: () => void = () => window.location.reload(),
  now: () => number = Date.now,
): void {
  target.addEventListener('vite:preloadError', (event) => {
    try {
      const last = Number(window.sessionStorage.getItem(RELOAD_FLAG))
      if (Number.isFinite(last) && last > 0 && now() - last < RELOAD_WINDOW_MS) return
      window.sessionStorage.setItem(RELOAD_FLAG, String(now()))
    } catch {
      return
    }
    event.preventDefault()
    reload()
  })
}
