import { useQuery } from '@tanstack/react-query'
import { fetchExternal } from '../../lib/fetchExternal'
import { queryKeys } from '../../lib/queryKeys'

interface WeatherData {
  current: {
    temperature_2m: number
    weather_code: number
    wind_speed_10m: number
    relative_humidity_2m: number
  }
  daily: {
    temperature_2m_max: number[]
    temperature_2m_min: number[]
    weather_code: number[]
  }
}

async function fetchWeatherData(lat: number, lng: number): Promise<WeatherData> {
  const params = new URLSearchParams({
    latitude: lat.toString(),
    longitude: lng.toString(),
    current: 'temperature_2m,weather_code,wind_speed_10m,relative_humidity_2m',
    daily: 'temperature_2m_max,temperature_2m_min,weather_code',
  })

  return fetchExternal<WeatherData>(`https://api.open-meteo.com/v1/forecast?${params}`)
}

export function useWeather(latitude: number, longitude: number) {
  return useQuery({
    queryKey: queryKeys.weather(latitude, longitude),
    queryFn: () => fetchWeatherData(latitude, longitude),
    staleTime: 10 * 60 * 1000,
    refetchInterval: 10 * 60 * 1000,
  })
}
