import { lazy } from 'react'

export const LazyLocationPicker = lazy(() =>
  import('./LocationPicker').then((module) => ({ default: module.LocationPicker })),
)
