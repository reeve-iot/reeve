import { useCallback, useEffect, useRef } from 'react'

export function useStableEmit(onChange: (json: string) => void): (json: string) => void {
  const ref = useRef(onChange)
  useEffect(() => {
    ref.current = onChange
  })
  return useCallback((json: string) => ref.current(json), [])
}
