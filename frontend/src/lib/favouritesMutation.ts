import { queryKeys } from './queryKeys'

export const FAVOURITES_MUTATION_KEY = queryKeys.userPreferences.me

export const FAVOURITES_MUTATION_SCOPE = { id: 'user-preferences-favourites' } as const
