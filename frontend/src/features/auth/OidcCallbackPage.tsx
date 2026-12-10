import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useLocation, useNavigate } from 'react-router-dom'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import type { OidcCallbackResponse } from '../../contracts/authContracts'
import { apiClient } from '../../lib/api'
import { ErrorState, FullPageMessage } from '../ui/States'
import { TwoFactorChallenge } from './TwoFactorChallenge'
import { clearBindingVerifier } from './challengeBinding'
import { rememberProviderProof, takeProviderHandoff } from './stepUpProviderRoundTrip'
import { useAuthStore } from './authStore'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'

export function OidcCallbackPage() {
  const location = useLocation()
  const navigate = useNavigate()
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)

  const [providerStepUp] = useState(() =>
    takeProviderHandoff(new URLSearchParams(location.search).get('state')))

  const stepUpMutation = useMutation({
    mutationFn: () =>
      apiClient.auth.completeStepUpProvider({
        state: new URLSearchParams(location.search).get('state') ?? '',
        code: new URLSearchParams(location.search).get('code') ?? undefined,
        bindingVerifier: providerStepUp?.bindingVerifier,
      }),
    onSuccess: (data) => {
      if (providerStepUp === null) return
      rememberProviderProof({
        purpose: providerStepUp.purpose,
        token: data.stepUpToken,
        expiresAt: data.expiresAt,
        returnTo: providerStepUp.returnTo,
        resumeContext: providerStepUp.resumeContext,
      })
      void navigate(providerStepUp.returnTo, { replace: true })
    },
  })

  const { mutate: completeStepUp } = stepUpMutation
  const stepUpStartedRef = useRef(false)
  useEffect(() => {
    if (providerStepUp === null || providerStepUp.expired || stepUpStartedRef.current) {
      return
    }
    stepUpStartedRef.current = true
    completeStepUp()
  }, [providerStepUp, completeStepUp])

  const callbackQuery = useQuery({
    queryKey: ['auth', 'oidc-callback', location.search],
    queryFn: () => apiClient.auth.handleOidcCallback(new URLSearchParams(location.search)),
    enabled: providerStepUp === null,
    retry: false,
  })

  const result = callbackQuery.data

  const nativeRedirect: Extract<OidcCallbackResponse, { nativeRedirectUri: string }> | null =
    result !== undefined && 'nativeRedirectUri' in result ? result : null
  const twoFactor: Extract<OidcCallbackResponse, { requires2Fa: true }> | null =
    result !== undefined && 'challengeToken' in result ? result : null
  const session: Extract<OidcCallbackResponse, { userLinked: boolean }> | null =
    result !== undefined && 'user' in result && result.user != null ? result : null

  useEffect(() => {
    if (nativeRedirect) {
      window.location.assign(nativeRedirect.nativeRedirectUri)
      return
    }

    if (session) {
      setAuthenticated(session.user)
      void navigate(POST_AUTH_LANDING_PATH, { replace: true })
    }
  }, [nativeRedirect, session, navigate, setAuthenticated])

  if (providerStepUp !== null) {
    if (providerStepUp.expired || stepUpMutation.isError) {
      return (
        <Box
          sx={{
            minHeight: '100vh',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            bgcolor: 'background.default',
            p: 3,
          }}
        >
          <Paper elevation={2} sx={{ width: '100%', maxWidth: 560, p: 4, borderRadius: 2 }}>
            <ErrorState
              title="That confirmation did not complete"
              description={
                'Your identity provider did not confirm this was you, or the confirmation ran out '
                + 'of time. Go back and try again.'
              }
              action={
                <Button
                  color="inherit"
                  size="small"
                  onClick={() => navigate(providerStepUp.returnTo, { replace: true })}
                >
                  Back
                </Button>
              }
            />
          </Paper>
        </Box>
      )
    }
    return (
      <FullPageMessage
        title="Finishing your confirmation"
        description="Checking with your identity provider that this really was you."
      />
    )
  }

  if (nativeRedirect) {
    return (
      <FullPageMessage
        title="Returning to the Reeve app"
        description="Sign-in is complete in the browser. You can close this tab."
      />
    )
  }

  if (twoFactor) {
    return (
      <TwoFactorChallenge
        key={twoFactor.challengeToken}
        challengeToken={twoFactor.challengeToken}
        availableMethods={twoFactor.availableMethods ?? []}
        onCancel={() => {
          clearBindingVerifier()
          void navigate('/login', { replace: true })
        }}
      />
    )
  }

  if (callbackQuery.isPending) {
    return <FullPageMessage title="Completing OIDC sign-in" description="Finalizing the callback and establishing your household session." />
  }

  if (callbackQuery.error) {
    return (
      <Box
        sx={{
          minHeight: '100vh',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          bgcolor: 'background.default',
          p: 3,
        }}
      >
        <Paper elevation={2} sx={{ width: '100%', maxWidth: 560, p: 4, borderRadius: 2 }}>
          <ErrorState
            title="OIDC sign-in failed"
            description={callbackQuery.error.message}
            action={
              <Button
                color="inherit"
                size="small"
                onClick={() => {
                  clearBindingVerifier()
                  void navigate('/login', { replace: true })
                }}
              >
                Back to sign-in
              </Button>
            }
          />
        </Paper>
      </Box>
    )
  }

  return <FullPageMessage title="Redirecting" description="Your session is ready." />
}
