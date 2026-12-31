import StarBorderIcon from '@mui/icons-material/StarBorder'
import StarIcon from '@mui/icons-material/Star'
import IconButton from '@mui/material/IconButton'
import Tooltip from '@mui/material/Tooltip'
import { useIsMutating, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import type { UserPreferencesResponse } from '../contracts/generated/dashboards'
import { apiClient } from '../lib/api'
import { FAVOURITES_MUTATION_KEY, FAVOURITES_MUTATION_SCOPE } from '../lib/favouritesMutation'
import { updateCachedPreferences } from '../lib/preferencesCache'
import { currentSessionGeneration, isSessionGenerationStale } from '../lib/queryClient'
import { queryKeys } from '../lib/queryKeys'

const ADD_LABEL = 'Add to favourites'
const REMOVE_LABEL = 'Remove from favourites'
const UNAVAILABLE_LABEL = 'Favourites unavailable'

export interface FavouriteStarProps {
  deviceId: string
  deviceName?: string
  onImage?: boolean
  revealOnHover?: boolean
}

export function FavouriteStar({ deviceId, deviceName, onImage = false, revealOnHover = false }: FavouriteStarProps) {
  const queryClient = useQueryClient()

  const preferencesQuery = useQuery({
    queryKey: queryKeys.userPreferences.me,
    queryFn: ({ signal }) => apiClient.users.getMyPreferences(signal),
  })

  const baseline = preferencesQuery.data?.favoriteDeviceIds
  const isFavourite = baseline?.includes(deviceId) ?? false

  const updateFavourite = useMutation({
    mutationKey: FAVOURITES_MUTATION_KEY,
    scope: FAVOURITES_MUTATION_SCOPE,
    mutationFn: (add: boolean) =>
      add ? apiClient.users.addMyFavourite(deviceId) : apiClient.users.removeMyFavourite(deviceId),
    onMutate: async (add) => {
      await queryClient.cancelQueries({ queryKey: queryKeys.userPreferences.me })
      const previous = queryClient.getQueryData<UserPreferencesResponse>(
        queryKeys.userPreferences.me,
      )
      updateCachedPreferences(queryClient, (current) => {
        const others = current.favoriteDeviceIds.filter((id) => id !== deviceId)
        return { ...current, favoriteDeviceIds: add ? [...others, deviceId] : others }
      })
      return { previous, sessionGeneration: currentSessionGeneration() }
    },
    onSettled: (answer, _error, _add, context) => {
      if (isSessionGenerationStale(context?.sessionGeneration)) return
      const favoriteDeviceIds = (answer ?? context?.previous)?.favoriteDeviceIds
      if (favoriteDeviceIds) {
        updateCachedPreferences(queryClient, (current) => ({ ...current, favoriteDeviceIds }))
      }
      void queryClient.invalidateQueries({ queryKey: queryKeys.userPreferences.me })
    },
  })

  const favouritesWritesInFlight = useIsMutating({ mutationKey: FAVOURITES_MUTATION_KEY })

  const canToggle = baseline !== undefined && favouritesWritesInFlight === 0

  const handleClick = () => {
    if (baseline === undefined) return
    if (queryClient.isMutating({ mutationKey: FAVOURITES_MUTATION_KEY }) > 0) return

    updateFavourite.mutate(!isFavourite)
  }

  const action =
    baseline === undefined ? UNAVAILABLE_LABEL : isFavourite ? REMOVE_LABEL : ADD_LABEL
  const label = deviceName ? `${action}: ${deviceName}` : action

  return (
    <Tooltip title={action}>
      <span>
        <IconButton
          size="small"
          color={isFavourite ? 'warning' : 'default'}
          aria-label={label}
          sx={{
            // eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes
            ...(onImage && !isFavourite ? { color: 'common.white' } : {}),
            ...(revealOnHover && !isFavourite
              ? {
                  opacity: 0,
                  transition: 'opacity 120ms',
                  '[data-reveals-star]:hover &, [data-reveals-star]:has(:focus-visible) &': { opacity: 1 },
                  '@media (hover: none)': { display: 'none' },
                }
              : {}),
          }}
          onClick={handleClick}
          disabled={!canToggle}
        >
          {isFavourite ? <StarIcon fontSize="small" /> : <StarBorderIcon fontSize="small" />}
        </IconButton>
      </span>
    </Tooltip>
  )
}
