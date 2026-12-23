import { useCallback, useSyncExternalStore } from 'react'

export function useCoveredByOverlay(element: HTMLElement | null): boolean {
  const subscribe = useCallback(
    (onChange: () => void) => {
      const observer = new MutationObserver(onChange)
      for (let node = element; node; node = node.parentElement) {
        observer.observe(node, { attributeFilter: ['aria-hidden'] })
      }
      return () => observer.disconnect()
    },
    [element],
  )

  return useSyncExternalStore(subscribe, () => Boolean(element?.closest('[aria-hidden="true"]')))
}
