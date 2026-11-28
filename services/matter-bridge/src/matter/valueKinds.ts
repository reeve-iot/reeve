export const MATTER_LEVEL_MIN = 1;
export const MATTER_LEVEL_MAX = 254;

export function clampInt(value: number, min: number, max: number): number {
  const rounded = Math.round(value);
  if (rounded < min) {
    return min;
  }
  if (rounded > max) {
    return max;
  }
  return rounded;
}

export function brightnessToLevel(brightnessPercent: number): number {
  const clampedPercent = Math.max(0, Math.min(100, brightnessPercent));
  const level = Math.round((clampedPercent / 100) * 253) + 1;
  return clampInt(level, MATTER_LEVEL_MIN, MATTER_LEVEL_MAX);
}

export function levelToBrightness(level: number): number {
  const clampedLevel = clampInt(level, MATTER_LEVEL_MIN, MATTER_LEVEL_MAX);
  return Math.round(((clampedLevel - 1) / 253) * 100);
}

export function kelvinToMireds(
  kelvin: number,
  physicalMinMireds = 1,
  physicalMaxMireds = 0xfeff,
): number {
  if (kelvin <= 0) {
    return clampInt(physicalMaxMireds, physicalMinMireds, physicalMaxMireds);
  }
  const mireds = 1_000_000 / kelvin;
  return clampInt(mireds, physicalMinMireds, physicalMaxMireds);
}

export function miredsToKelvin(mireds: number): number {
  if (mireds <= 0) {
    return 0;
  }
  return Math.round(1_000_000 / mireds);
}

export const MATTER_INT16_MIN = -0x8000;
export const MATTER_INT16_MAX = 0x7fff;

export function celsiusToCentidegrees(celsius: number): number {
  return clampInt(celsius * 100, MATTER_INT16_MIN, MATTER_INT16_MAX);
}

export function centidegreesToCelsius(centi: number): number {
  return Math.round(centi) / 100;
}

export function celsiusToDecidegrees(celsius: number): number {
  return clampInt(celsius * 10, -127, 127);
}

export function decidegreesToCelsius(deci: number): number {
  return Math.round(deci) / 10;
}

export function percentToPercent100ths(percent: number): number {
  return clampInt(percent * 100, 0, 10000);
}

export function percent100thsToPercent(p100: number): number {
  return Math.round(clampInt(p100, 0, 10000) / 100);
}

export function percentToCentipercent(percent: number): number {
  return clampInt(percent * 100, 0, 10000);
}

export function batteryPercentToHalfPercent(percent: number): number {
  return clampInt(percent * 2, 0, 200);
}

export function halfPercentToBatteryPercent(half: number): number {
  return Math.round(clampInt(half, 0, 200) / 2);
}

export function luxToMatter(lux: number): number {
  if (lux <= 1) {
    return 0;
  }
  return clampInt(10000 * Math.log10(lux) + 1, 1, 0xfffe);
}

export function matterToLux(measured: number): number {
  if (measured <= 0) {
    return 0;
  }
  return Math.round(10 ** ((measured - 1) / 10000));
}

export function hectopascalToMatterPressure(hpa: number): number {
  return clampInt((hpa / 10) * 10, MATTER_INT16_MIN, MATTER_INT16_MAX);
}

export function matterPressureToHectopascal(measured: number): number {
  return Math.round((measured / 10) * 10);
}

const MATTER_INT64_MIN = -(2n ** 63n);
const MATTER_INT64_MAX = 2n ** 63n - 1n;

export function scaleToMilliBigInt(value: number): bigint {
  const milli = BigInt(Math.round(value * 1000));
  if (milli < MATTER_INT64_MIN) {
    return MATTER_INT64_MIN;
  }
  if (milli > MATTER_INT64_MAX) {
    return MATTER_INT64_MAX;
  }
  return milli;
}

export function milliToBase(milli: number | bigint): number {
  return Number(milli) / 1000;
}

export const MATTER_HUE_MAX = 254;
export const MATTER_SATURATION_MAX = 254;
export const MATTER_XY_MAX = 0xfeff;

export function hueDegreesToMatter(hueDegrees: number): number {
  const wrapped = ((hueDegrees % 360) + 360) % 360;
  return clampInt((wrapped / 360) * MATTER_HUE_MAX, 0, MATTER_HUE_MAX);
}

export function matterHueToDegrees(matterHue: number): number {
  return Math.round((clampInt(matterHue, 0, MATTER_HUE_MAX) / MATTER_HUE_MAX) * 360);
}

export function saturationPercentToMatter(saturationPercent: number): number {
  return clampInt((Math.max(0, Math.min(100, saturationPercent)) / 100) * MATTER_SATURATION_MAX, 0, MATTER_SATURATION_MAX);
}

export function matterSaturationToPercent(matterSaturation: number): number {
  return Math.round((clampInt(matterSaturation, 0, MATTER_SATURATION_MAX) / MATTER_SATURATION_MAX) * 100);
}

export function xyToMatter(xy: number): number {
  return clampInt(Math.max(0, Math.min(1, xy)) * 65535, 0, MATTER_XY_MAX);
}

export function matterToXy(matter: number): number {
  return clampInt(matter, 0, MATTER_XY_MAX) / 65535;
}

function srgbToLinear(channel: number): number {
  const c = Math.max(0, Math.min(255, channel)) / 255;
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
}

function linearToSrgb(linear: number): number {
  const c = Math.max(0, Math.min(1, linear));
  const v = c <= 0.0031308 ? c * 12.92 : 1.055 * c ** (1 / 2.4) - 0.055;
  return clampInt(v * 255, 0, 255);
}

export function rgbToHsv(red: number, green: number, blue: number): {
  hueDegrees: number;
  saturationPercent: number;
  valuePercent: number;
} {
  const r = Math.max(0, Math.min(255, red)) / 255;
  const g = Math.max(0, Math.min(255, green)) / 255;
  const b = Math.max(0, Math.min(255, blue)) / 255;
  const max = Math.max(r, g, b);
  const min = Math.min(r, g, b);
  const delta = max - min;
  let hue = 0;
  if (delta !== 0) {
    if (max === r) {
      hue = 60 * (((g - b) / delta) % 6);
    } else if (max === g) {
      hue = 60 * ((b - r) / delta + 2);
    } else {
      hue = 60 * ((r - g) / delta + 4);
    }
  }
  if (hue < 0) {
    hue += 360;
  }
  const saturation = max === 0 ? 0 : delta / max;
  return {
    hueDegrees: Math.round(hue),
    saturationPercent: Math.round(saturation * 100),
    valuePercent: Math.round(max * 100),
  };
}

export function hsvToRgb(hueDegrees: number, saturationPercent: number, valuePercent: number): {
  red: number;
  green: number;
  blue: number;
} {
  const h = (((hueDegrees % 360) + 360) % 360) / 60;
  const s = Math.max(0, Math.min(100, saturationPercent)) / 100;
  const v = Math.max(0, Math.min(100, valuePercent)) / 100;
  const c = v * s;
  const x = c * (1 - Math.abs((h % 2) - 1));
  const m = v - c;
  let r = 0;
  let g = 0;
  let b = 0;
  if (h < 1) {
    [r, g, b] = [c, x, 0];
  } else if (h < 2) {
    [r, g, b] = [x, c, 0];
  } else if (h < 3) {
    [r, g, b] = [0, c, x];
  } else if (h < 4) {
    [r, g, b] = [0, x, c];
  } else if (h < 5) {
    [r, g, b] = [x, 0, c];
  } else {
    [r, g, b] = [c, 0, x];
  }
  return {
    red: clampInt((r + m) * 255, 0, 255),
    green: clampInt((g + m) * 255, 0, 255),
    blue: clampInt((b + m) * 255, 0, 255),
  };
}

export function rgbToXy(red: number, green: number, blue: number): { x: number; y: number } {
  const r = srgbToLinear(red);
  const g = srgbToLinear(green);
  const b = srgbToLinear(blue);
  const X = r * 0.4124 + g * 0.3576 + b * 0.1805;
  const Y = r * 0.2126 + g * 0.7152 + b * 0.0722;
  const Z = r * 0.0193 + g * 0.1192 + b * 0.9505;
  const sum = X + Y + Z;
  if (sum === 0) {
    return { x: 0, y: 0 };
  }
  return { x: X / sum, y: Y / sum };
}

export function xyToRgb(x: number, y: number, brightness = 1): { red: number; green: number; blue: number } {
  if (y <= 0) {
    return { red: 0, green: 0, blue: 0 };
  }
  const Y = Math.max(0, Math.min(1, brightness));
  const X = (Y / y) * x;
  const Z = (Y / y) * (1 - x - y);
  let r = X * 3.2406 - Y * 1.5372 - Z * 0.4986;
  let g = -X * 0.9689 + Y * 1.8758 + Z * 0.0415;
  let b = X * 0.0557 - Y * 0.204 + Z * 1.057;
  const peak = Math.max(r, g, b, 1);
  r /= peak;
  g /= peak;
  b /= peak;
  return { red: linearToSrgb(r), green: linearToSrgb(g), blue: linearToSrgb(b) };
}
