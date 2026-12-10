import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useNavigate, useSearchParams } from 'react-router-dom'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Divider from '@mui/material/Divider'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { ErrorState } from '../ui/States'
import { TwoFactorChallenge } from './TwoFactorChallenge'
import { clearBindingVerifier, mintBindingVerifier } from './challengeBinding'
import { useAuthStore } from './authStore'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'
import { ReeveMark } from '../../components/ReeveMark'
import { LoginBrandPanel } from './LoginBrandPanel'

export function LoginPage() {
  const navigate = useNavigate()
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)
  const setPendingPasswordChange = useAuthStore((state) => state.setPendingPasswordChange)
  const flagLowBackupCodes = useAuthStore((state) => state.flagLowBackupCodes)
  const [credentials, setCredentials] = useState({
    userName: '',
    password: '',
  })
  const [oidcError, setOidcError] = useState<string | null>(null)

  const [searchParams, setSearchParams] = useSearchParams()
  const [challenge, setChallenge] = useState<{ token: string; methods: string[] } | null>(null)

  const handoffToken = searchParams.get('challengeToken') || null
  const activeChallenge =
    challenge ??
    (handoffToken !== null
      ? { token: handoffToken, methods: searchParams.getAll('method') }
      : null)

  const loginOptionsQuery = useQuery({
    queryKey: queryKeys.auth.loginOptions,
    queryFn: ({ signal }) => apiClient.auth.getLoginOptions(signal),
  })

  const localLoginEnabled = loginOptionsQuery.data?.localLoginEnabled ?? true
  const oidcProviders = loginOptionsQuery.data?.oidcProviders ?? []

  const loginMutation = useMutation({
    mutationFn: apiClient.auth.login,
    onSuccess: (response) => {
      if (response.requiresPasswordChange) {
        setPendingPasswordChange()
        void navigate('/change-password', { replace: true })
        return
      }

      if (response.user && response.lowBackupCodes) {
        setAuthenticated(response.user)
        flagLowBackupCodes()
        void navigate('/backup-codes-low', { replace: true })
        return
      }

      if (response.requires2Fa && response.challengeToken) {
        setChallenge({ token: response.challengeToken, methods: response.availableMethods ?? [] })
        return
      }

      if (response.user) {
        setAuthenticated(response.user)
        void navigate(POST_AUTH_LANDING_PATH, { replace: true })
      }
    },
  })

  const oidcMutation = useMutation({
    mutationFn: apiClient.auth.createOidcChallenge,
    onSuccess: (response) => {
      window.location.assign(response.authorizationUrl)
    },
    onError: (error) => {
      setOidcError(error.message)
    },
  })

  function handleSubmit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    loginMutation.mutate({ ...credentials, bindingVerifier: mintBindingVerifier() })
  }

  function startOidcSignIn(providerId: string) {
    setOidcError(null)
    oidcMutation.mutate({ providerId, bindingVerifier: mintBindingVerifier() })
  }

  function dismissChallenge() {
    setChallenge(null)
    clearBindingVerifier()
    if (handoffToken !== null) {
      setSearchParams({}, { replace: true })
    }
  }

  if (activeChallenge) {
    return (
      <TwoFactorChallenge
        key={activeChallenge.token}
        challengeToken={activeChallenge.token}
        availableMethods={activeChallenge.methods}
        onCancel={dismissChallenge}
      />
    )
  }

  return (
    <Box
      sx={{
        minHeight: '100vh',
        display: 'flex',
        bgcolor: 'background.default',
      }}
    >
      <LoginBrandPanel />

      <Box
        sx={{
          flex: 1,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          p: { xs: 3, sm: 6 },
        }}
      >
        <Paper
          elevation={2}
          sx={{
            width: '100%',
            maxWidth: { xs: 440, lg: 500, xl: 620 },
            p: { xs: 3, sm: 4, xl: 6 },
            '@media (min-width:2200px)': { maxWidth: 720 },
            borderRadius: 2,
          }}
        >
          <Box sx={{ display: { xs: 'flex', md: 'none' }, color: 'text.primary', mb: 2 }}>
            <ReeveMark size={32} />
          </Box>
          <Typography
            variant="h4"
            component="h1"
            color="textPrimary"
            sx={{ fontWeight: 600, fontSize: { xl: '2.25rem' }, mb: 3.5, '@media (min-width:2200px)': { fontSize: '2.75rem', mb: 5 } }}
          >
            Sign in to Reeve
          </Typography>

          {localLoginEnabled && (
            <Box component="form" onSubmit={handleSubmit}>
              <Stack spacing={2} sx={{ '@media (min-width:2200px)': { gap: 3, '& .MuiInputBase-input, & .MuiInputLabel-root': { fontSize: '1.125rem' } } }}>
                <TextField
                  label="User name"
                  value={credentials.userName}
                  onChange={(event) => setCredentials((current) => ({ ...current, userName: event.target.value }))}
                  autoComplete="username"
                  fullWidth
                />
                <TextField
                  label="Password"
                  type="password"
                  value={credentials.password}
                  onChange={(event) => setCredentials((current) => ({ ...current, password: event.target.value }))}
                  placeholder="Enter password"
                  autoComplete="current-password"
                  fullWidth
                />
                <Button
                  type="submit"
                  variant="contained"
                  color="primary"
                  fullWidth
                  disabled={loginMutation.isPending}
                  sx={{ py: { xs: 1.25, xl: 1.75 }, '@media (min-width:2200px)': { fontSize: '1.0625rem' } }}
                >
                  {loginMutation.isPending ? 'Signing in…' : 'Sign in'}
                </Button>
              </Stack>
            </Box>
          )}

          {localLoginEnabled && loginMutation.error ? (
            <Box sx={{ mt: 2 }}>
              <ErrorState title="Sign-in failed" description={loginMutation.error.message} />
            </Box>
          ) : null}

          {localLoginEnabled && oidcProviders.length > 0 && (
            <Divider sx={{ my: 3 }}>
              <Typography variant="caption" color="textSecondary">
                or sign in with
              </Typography>
            </Divider>
          )}

          <Stack spacing={1.5}>
            {oidcProviders.map((provider) => (
              <Button
                key={provider.id}
                type="button"
                variant="outlined"
                color="primary"
                fullWidth
                onClick={() => startOidcSignIn(provider.id)}
                disabled={oidcMutation.isPending}
                sx={{ py: 1.25 }}
              >
                <Typography variant="button" sx={{ fontWeight: 700 }}>
                  {provider.name}
                </Typography>
              </Button>
            ))}

          </Stack>

          {loginOptionsQuery.error ? (
            <Box sx={{ mt: 2 }}>
              <ErrorState title="Could not load login options" description={loginOptionsQuery.error.message} />
            </Box>
          ) : null}
          {oidcError ? (
            <Box sx={{ mt: 2 }}>
              <ErrorState title="Could not start sign-in with that provider" description={oidcError} />
            </Box>
          ) : null}
        </Paper>
      </Box>
    </Box>
  )
}
