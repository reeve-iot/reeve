import CssBaseline from '@mui/material/CssBaseline'
import { QueryClientProvider } from '@tanstack/react-query'
import { createBrowserRouter, RouterProvider } from 'react-router-dom'
import { AuthBootstrap } from '../features/auth/AuthBootstrap'
import { CriticalConfirmationHost } from '../features/devices/critical/CriticalConfirmationHost'
import { reportRouteError } from '../lib/errorReporting'
import { queryClient } from '../lib/queryClient'
import { AppThemeProvider } from '../lib/theme-provider'
import { appRoutes } from './router'

const router = createBrowserRouter(appRoutes)

export function AppProviders() {
  return (
    <AppThemeProvider>
      <CssBaseline />
      <QueryClientProvider client={queryClient}>
        <AuthBootstrap />
        <RouterProvider router={router} onError={reportRouteError} />
        <CriticalConfirmationHost />
      </QueryClientProvider>
    </AppThemeProvider>
  )
}
