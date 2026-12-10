import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import { apiClient } from '../../lib/api'
import { ErrorState } from '../ui/States'
import { useAuthStore } from './authStore'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'
import { PageHeader } from '../../components/PageHeader'

export function ChangePasswordPage() {
  const navigate = useNavigate()
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)
  const [form, setForm] = useState({
    currentPassword: '',
    newPassword: '',
    confirmPassword: '',
  })
  const [validationMessage, setValidationMessage] = useState<string | null>(null)

  const mutation = useMutation({
    mutationFn: apiClient.auth.changeBootstrapPassword,
    onSuccess: (user) => {
      setAuthenticated(user)
      void navigate(POST_AUTH_LANDING_PATH, { replace: true })
    },
  })

  function handleSubmit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    if (form.newPassword !== form.confirmPassword) {
      setValidationMessage('The new password confirmation does not match.')
      return
    }

    if (!form.newPassword.trim()) {
      setValidationMessage('Enter a new password before continuing.')
      return
    }

    setValidationMessage(null)
    mutation.mutate({
      currentPassword: form.currentPassword,
      newPassword: form.newPassword,
    })
  }

  return (
    <Box
      sx={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'background.default',
        p: { xs: 3, sm: 4 },
      }}
    >
      <Paper
        elevation={2}
        sx={{
          width: '100%',
          maxWidth: 480,
          p: { xs: 3, sm: 4 },
          borderRadius: 2,
        }}
      >
        <Box sx={{ mb: 3 }}>
          <PageHeader
            title="Choose your own password"
            subtitle="Replace the setup password to finish signing in."
          />
        </Box>

        <Box component="form" onSubmit={handleSubmit}>
          <Stack spacing={2}>
            <TextField
              label="Current password"
              type="password"
              value={form.currentPassword}
              onChange={(event) => setForm((current) => ({ ...current, currentPassword: event.target.value }))}
              autoComplete="current-password"
              fullWidth
              size="small"
            />
            <TextField
              label="New password"
              type="password"
              value={form.newPassword}
              onChange={(event) => setForm((current) => ({ ...current, newPassword: event.target.value }))}
              autoComplete="new-password"
              fullWidth
              size="small"
            />
            <TextField
              label="Confirm new password"
              type="password"
              value={form.confirmPassword}
              onChange={(event) => setForm((current) => ({ ...current, confirmPassword: event.target.value }))}
              autoComplete="new-password"
              fullWidth
              size="small"
            />
            <Button
              type="submit"
              variant="contained"
              color="primary"
              fullWidth
              disabled={mutation.isPending}
              sx={{ py: 1.25 }}
            >
              {mutation.isPending ? 'Securing account…' : 'Change password and continue'}
            </Button>
          </Stack>
        </Box>

        {validationMessage ? (
          <Box sx={{ mt: 2 }}>
            <ErrorState title="Password update blocked" description={validationMessage} />
          </Box>
        ) : null}
        {mutation.error ? (
          <Box sx={{ mt: 2 }}>
            <ErrorState title="Password update failed" description={mutation.error.message} />
          </Box>
        ) : null}
      </Paper>
    </Box>
  )
}
