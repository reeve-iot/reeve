import { useEffect, useState } from 'react'

export function useDebouncedSearchInput(initial = '', delayMs = 300) {
  const [value, setValue] = useState(initial)
  const [debounced, setDebounced] = useState(initial)
  useEffect(() => {
    const timeout = window.setTimeout(() => setDebounced(value), delayMs)
    return () => window.clearTimeout(timeout)
  }, [value, delayMs])
  return { value, debounced, setValue }
}
