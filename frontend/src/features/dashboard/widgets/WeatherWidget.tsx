import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { fetchExternal } from '../../../lib/fetchExternal'
import type { WeatherWidget as WeatherWidgetType } from '../types'
import { formatNumber } from '../../../lib/formatNumber'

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

const getWeatherIcon = (code: number): string => {
  if (code === 0 || code === 1) return '☀️'
  if (code === 2) return '⛅'
  if (code === 3) return '☁️'
  if (code === 45 || code === 48) return '🌫️'
  if (code === 51 || code === 53 || code === 55 || code === 61 || code === 63 || code === 65 || code === 80 || code === 81 || code === 82) return '🌧️'
  if (code === 71 || code === 73 || code === 75 || code === 77 || code === 85 || code === 86) return '❄️'
  if (code === 80 || code === 81 || code === 82) return '🌦️'
  if (code === 95 || code === 96 || code === 99) return '⛈️'
  return '🌡️'
}

const getWeatherDescription = (code: number): string => {
  if (code === 0) return 'Clear'
  if (code === 1) return 'Mainly clear'
  if (code === 2) return 'Partly cloudy'
  if (code === 3) return 'Overcast'
  if (code === 45 || code === 48) return 'Foggy'
  if (code === 51 || code === 53 || code === 55) return 'Drizzle'
  if (code === 61 || code === 63 || code === 65 || code === 80 || code === 81 || code === 82) return 'Rainy'
  if (code === 71 || code === 73 || code === 75 || code === 77 || code === 85 || code === 86) return 'Snowy'
  if (code === 95 || code === 96 || code === 99) return 'Thunderstorm'
  return 'Unknown'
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

interface WeatherWidgetProps {
  widget: WeatherWidgetType
}

export function WeatherWidget({ widget }: WeatherWidgetProps) {
  const { data: weather, isLoading, error } = useQuery({
    queryKey: queryKeys.weather(widget.latitude, widget.longitude),
    queryFn: () => fetchWeatherData(widget.latitude, widget.longitude),
    staleTime: 10 * 60 * 1000,
    refetchInterval: 10 * 60 * 1000,
  })

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 150 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (error || !weather) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="error">Failed to load weather data</Alert>
      </Box>
    )
  }

  const isCelsius = widget.units === 'metric'
  const temp = isCelsius ? weather.current.temperature_2m : (weather.current.temperature_2m * 9/5) + 32
  const tempUnit = isCelsius ? '°C' : '°F'
  const windSpeedUnit = isCelsius ? 'km/h' : 'mph'
  const windSpeed = isCelsius ? weather.current.wind_speed_10m : weather.current.wind_speed_10m * 0.6214

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, p: 2, height: '100%' }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 2 }}>
        <Typography variant="h2" sx={{ fontSize: '3rem' }}>
          {getWeatherIcon(weather.current.weather_code)}
        </Typography>
        <Box>
          <Typography variant="h4">{Math.round(temp)}{tempUnit}</Typography>
          <Typography variant="body2" color="textSecondary">
            {getWeatherDescription(weather.current.weather_code)}
          </Typography>
          <Typography variant="caption" color="textSecondary">
            Humidity: {formatNumber(weather.current.relative_humidity_2m, 'percent')} | Wind: {Math.round(windSpeed)} {windSpeedUnit}
          </Typography>
        </Box>
      </Box>

      <Typography variant="subtitle2" sx={{ fontSize: '0.85rem', fontWeight: 600, mt: 1 }}>
        5-day forecast
      </Typography>
      <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap' }}>
        {weather.daily.weather_code.slice(0, 5).map((code, idx) => {
          const maxTemp = isCelsius
            ? weather.daily.temperature_2m_max[idx]
            : (weather.daily.temperature_2m_max[idx] * 9/5) + 32
          const minTemp = isCelsius
            ? weather.daily.temperature_2m_min[idx]
            : (weather.daily.temperature_2m_min[idx] * 9/5) + 32

          return (
            <Box key={idx} sx={{ flex: { xs: '0 0 calc(50% - 4px)', sm: '0 0 calc(33.333% - 4px)' } }}>
              <Card variant="outlined" sx={{ p: 1, textAlign: 'center' }}>
                <CardContent sx={{ p: 1 }}>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                    {new Date(new Date().getTime() + idx * 24 * 60 * 60 * 1000).toLocaleDateString('en-US', {
                      weekday: 'short',
                    })}
                  </Typography>
                  <Typography sx={{ fontSize: '1.5rem', my: 0.5 }}>
                    {getWeatherIcon(code)}
                  </Typography>
                  <Typography variant="caption">
                    {Math.round(maxTemp)}° / {Math.round(minTemp)}°
                  </Typography>
                </CardContent>
              </Card>
            </Box>
          )
        })}
      </Box>

      <Typography variant="caption" color="textSecondary" sx={{ fontSize: '0.7rem', mt: 1 }}>
        Data by Open-Meteo (free, non-commercial)
      </Typography>
    </Box>
  )
}
