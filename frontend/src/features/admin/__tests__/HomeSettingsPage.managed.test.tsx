import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { leafletMockState, resetLeafletMockState } from '../../../test/leafletMockState'
import { featureKeys } from '../../../contracts/featureKeys'
import type { HomeResponse } from '../../../contracts/generated/home'
import { setupUser } from '../../../test/userEvent'
import { alertPage, wireAlert } from '../../../test/systemFixtures'
import { useAuthStore } from '../../auth/authStore'
import { HomeSettingsPage } from '../HomeSettingsPage'

const home: HomeResponse = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'Cabin',
  latitude: 40.7,
  longitude: -74,
  radiusMeters: 250,
  timeZoneId: 'America/New_York',
  createdAtUtc: '2026-01-01T00:00:00Z',
  locale: 'en-US',
  currency: 'USD',
}

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures }),
  })
}

function input(testId: string) {
  return screen.getByTestId(testId).querySelector('input') as HTMLInputElement
}

beforeEach(() => {
  resetLeafletMockState()
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(home)
})

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
  vi.restoreAllMocks()
})

describe('HomeSettingsPage — managed by the deployment', () => {
  it('shows the notice and the declared values read-only, with no Save button', async () => {
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)
    const user = setupUser()

    const timeZone = await screen.findByDisplayValue('America/New_York')
    expect(timeZone).toHaveAttribute('readonly')
    expect(within(screen.getByRole('status')).getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    for (const testId of ['home-latitude-input', 'home-longitude-input', 'home-radius-input']) {
      expect(input(testId)).toHaveAttribute('readonly')
      expect(input(testId)).toBeEnabled()
    }
    await user.type(timeZone, 'X')
    await user.type(input('home-latitude-input'), '9')
    expect(timeZone).toHaveValue('America/New_York')
    expect(input('home-latitude-input')).toHaveValue('40.7')
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument()
    expect(screen.queryByTestId('home-settings-save-button')).not.toBeInTheDocument()
  })

  it('shows the declared name, locale and currency read-only', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...home, name: 'Primary Home', locale: 'pl-PL', currency: null })
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect(await screen.findByDisplayValue('Primary Home')).toHaveAttribute('readonly')
    expect(input('home-locale-input')).toHaveValue('pl-PL')
    expect(input('home-locale-input')).toHaveAttribute('readonly')
    expect(input('home-currency-input')).toHaveValue('')
    expect(input('home-currency-input')).toHaveAttribute('placeholder', 'Not declared')
  })

  it('says a declared change is refused and names the reason, ignoring refusals of other sections', async () => {
    const asked: string[] = []
    server.use(http.get('/api/alerts', ({ request }) => {
      asked.push(request.url)
      return HttpResponse.json(alertPage([
        wireAlert({ kind: 'configuration.invalid', box: 'Cluster', parameters: { feature: 'home', replica: 'reeve-0' },
          message: "The managed configuration of 'home' is invalid on replica reeve-0: TimeZoneId is not a recognized IANA or Windows time zone identifier." }),
        wireAlert({ kind: 'configuration.invalid', box: 'Cluster', parameters: { feature: 'egress', replica: 'reeve-0' },
          message: "The managed configuration of 'egress' is invalid on replica reeve-0: bad rule." }),
      ]))
    }))
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    const notice = await screen.findByTestId('home-declaration-refused')
    expect(notice).toHaveTextContent('declares home settings that are refused')
    expect(notice).toHaveTextContent('TimeZoneId is not a recognized')
    expect(notice).not.toHaveTextContent('egress')
    expect(new URL(asked[0]).searchParams.get('kind')).toBe('configuration.invalid')
  })

  it('says the declaration is refused when the managed configuration files themselves are', async () => {
    server.use(http.get('/api/alerts', () => HttpResponse.json(alertPage([
      wireAlert({ kind: 'configuration.invalid', box: 'Cluster', parameters: { feature: 'files', replica: 'reeve-0' },
        message: "The managed configuration files are invalid on replica reeve-0: a file is not valid JSON." }),
    ]))))
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('home-declaration-refused')).toHaveTextContent('a file is not valid JSON')
  })

  it('shows a declared location at zero latitude and longitude as a location', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...home, latitude: 0, longitude: 0 })
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('map-marker')).toBeInTheDocument()
    expect(screen.queryByText(/location not set by the deployment/i)).not.toBeInTheDocument()
  })

  it('shows no refusal note while the declaration is applied', async () => {
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    await screen.findByDisplayValue('America/New_York')
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))
    expect(screen.queryByTestId('home-declaration-refused')).not.toBeInTheDocument()
  })

  it('shows the declared location on a map whose marker cannot be moved', async () => {
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect((await screen.findByTestId('map-marker')).getAttribute('data-draggable')).toBe('false')
    expect(leafletMockState.lastClick).toBeFalsy()
  })

  it('says the deployment set no location and shows no pin when it declares no coordinates', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...home, latitude: null, longitude: null })
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect(await screen.findByText(/location not set by the deployment/i)).toBeInTheDocument()
    expect(screen.getByDisplayValue('America/New_York')).toHaveAttribute('readonly')
    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
    expect(screen.queryByTestId('home-latitude-input')).not.toBeInTheDocument()
    expect(screen.queryByTestId('home-longitude-input')).not.toBeInTheDocument()
  })

  it('keeps a home without a location editable with the map when the home is kept in the database', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...home, latitude: null, longitude: null })
    signIn([])
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('home-settings-save-button')).toBeInTheDocument()
    expect(input('home-latitude-input')).not.toHaveAttribute('readonly')
    expect(screen.queryByText(/location not set by the deployment/i)).not.toBeInTheDocument()
  })

  it('keeps the demo content action available', async () => {
    signIn([featureKeys.home])
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('seed-demo-content-button')).toBeEnabled()
  })

  it('is editable and shows no notice when the home is kept in the database', async () => {
    signIn([])
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('home-settings-save-button')).toBeInTheDocument()
    expect(input('home-latitude-input')).not.toHaveAttribute('readonly')
    expect(screen.getByDisplayValue('America/New_York')).not.toHaveAttribute('readonly')
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })

  it('turns read-only on the first refused write and shows the values the server now answers', async () => {
    signIn([])
    const reloaded = { ...home, timeZoneId: 'Asia/Tokyo' }
    vi.spyOn(apiClient.home, 'get').mockResolvedValueOnce(home).mockResolvedValue(reloaded)
    server.use(
      http.put('/api/home/settings', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.home },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', () =>
        HttpResponse.json(buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] })),
      ),
    )
    render(<HomeSettingsPage />)

    await setupUser().click(await screen.findByTestId('home-settings-save-button'))

    expect(await within(await screen.findByRole('status')).findByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByDisplayValue('Asia/Tokyo')).toHaveAttribute('readonly'))
    expect(screen.queryByTestId('home-settings-save-button')).not.toBeInTheDocument()
  }, 15000)
})
