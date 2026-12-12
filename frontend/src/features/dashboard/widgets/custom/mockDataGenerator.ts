function randInt(min: number, max: number): number {
  return Math.floor(min + Math.random() * (max - min + 1));
}

function randFloat(min: number, max: number, dp = 1): number {
  return Number((min + Math.random() * (max - min)).toFixed(dp));
}

function pick<T>(arr: readonly T[]): T {
  return arr[Math.floor(Math.random() * arr.length)];
}

const NO_MOCK = Symbol('no-mock');

type MockStage = (key: string, leaf: string) => unknown;

const MEDIA_MOCKS: Array<[string, () => unknown]> = [
  ['title', () => pick(['Midnight City', 'Bohemian Rhapsody', 'Redbone', 'Teardrop'])],
  ['artist', () => pick(['M83', 'Queen', 'Childish Gambino', 'Massive Attack'])],
  ['album', () => pick(['Hurry Up, We’re Dreaming', 'A Night at the Opera'])],
  ['volume', () => randInt(0, 100)],
  ['duration', () => randInt(120, 320)],
  ['position', () => randInt(0, 120)],
  ['state', () => pick(['playing', 'paused', 'idle'])],
];

const DETECTION_FRAGMENTS = [
  'motion', 'occupancy', 'presence', 'contact', 'smoke', 'gas', 'leak', 'water', 'tamper', 'detected',
];

const mediaStage: MockStage = (key, leaf) => {
  if (!(key.includes('media') || key.includes('player'))) return NO_MOCK;
  const match = MEDIA_MOCKS.find(([fragment]) => leaf.includes(fragment));
  return match ? match[1]() : NO_MOCK;
};

const lightStage: MockStage = (_key, leaf) => {
  if (leaf.includes('brightness')) return randInt(0, 254);
  if (leaf === 'color_temp' || leaf.includes('colortemperature')) return randInt(150, 500);
  if (leaf === 'color') {
    return { r: randInt(0, 255), g: randInt(0, 255), b: randInt(0, 255) };
  }
  return NO_MOCK;
};

const electricityStage: MockStage = (_key, leaf) => {
  if (leaf === 'power') return randFloat(0, 3500, 1);
  if (leaf === 'energy') return randFloat(0, 5000, 2);
  if (leaf === 'voltage') return randFloat(225, 245, 1);
  if (leaf === 'current') return randFloat(0, 16, 2);
  return NO_MOCK;
};

const climateStage: MockStage = (_key, leaf) => {
  if (leaf.includes('temperature') || leaf === 'local_temperature') return randFloat(18, 24, 1);
  if (leaf.includes('humidity')) return randInt(30, 70);
  if (leaf === 'co2') return randInt(400, 1200);
  if (leaf.includes('pm25') || leaf === 'pm2.5') return randInt(0, 60);
  if (leaf.includes('battery')) return randInt(0, 100);
  if (leaf.includes('mode')) return pick(['heat', 'cool', 'auto', 'off']);
  return NO_MOCK;
};

const coverStage: MockStage = (_key, leaf) => {
  if (leaf.includes('position')) return randInt(0, 100);
  if (leaf.includes('tilt')) return randInt(0, 90);
  return NO_MOCK;
};

const securityStage: MockStage = (key, leaf) => {
  if (key.includes('alarm')) return pick(['disarmed', 'armed_home', 'armed_away', 'triggered']);
  if (key.includes('cover')) return pick(['OPEN', 'CLOSE', 'STOP']);
  if (leaf.includes('lock')) return pick(['LOCK', 'UNLOCK']);
  return NO_MOCK;
};

const switchStage: MockStage = (_key, leaf) => {
  if (DETECTION_FRAGMENTS.some((fragment) => leaf.includes(fragment))) return Math.random() > 0.7;
  if (leaf === 'state') return pick(['ON', 'OFF']);
  if (leaf.includes('ison') || leaf === 'on') return Math.random() > 0.5;
  return NO_MOCK;
};

const MOCK_STAGES: MockStage[] = [
  mediaStage,
  lightStage,
  electricityStage,
  climateStage,
  coverStage,
  securityStage,
  switchStage,
];

export function generateMockState(capability: string): unknown {
  const key = capability.toLowerCase();
  const leaf = key.includes('.') ? key.slice(key.lastIndexOf('.') + 1) : key;

  for (const stage of MOCK_STAGES) {
    const result = stage(key, leaf);
    if (result !== NO_MOCK) return result;
  }

  return randFloat(0, 100, 1);
}

function mockGuid(seed: number): string {
  const hex = (seed >>> 0).toString(16).padStart(12, '0').slice(-12);
  return `00000000-0000-4000-8000-${hex}`;
}

const TELEMETRY_UNITS: Array<[string[], string]> = [
  [['power'], 'W'],
  [['energy'], 'kWh'],
  [['voltage'], 'V'],
  [['current'], 'A'],
  [['temperature'], '°C'],
  [['humidity'], '%'],
  [['co2'], 'ppm'],
  [['position', 'brightness'], '%'],
];

function telemetryUnit(key: string): string | null {
  const match = TELEMETRY_UNITS.find(([fragments]) => fragments.some((fragment) => key.includes(fragment)));
  return match ? match[1] : null;
}

function telemetrySampleValue(capability: string): {
  numericValue: number | null;
  textValue: string | null;
  boolValue: boolean | null;
  unit: string | null;
} {
  const raw = generateMockState(capability);
  if (typeof raw === 'number') {
    const unit = telemetryUnit(capability.toLowerCase());
    return { numericValue: raw, textValue: null, boolValue: null, unit };
  }
  if (typeof raw === 'boolean') {
    return { numericValue: null, textValue: null, boolValue: raw, unit: null };
  }
  return { numericValue: null, textValue: String(raw), boolValue: null, unit: null };
}

export function generateMockHistory(capability: string): {
  deviceId: string;
  fromUtc: string;
  toUtc: string;
  telemetry: Array<{
    id: string;
    recordedAtUtc: string;
    metricName: string;
    numericValue: number | null;
    textValue: string | null;
    boolValue: boolean | null;
    unit: string | null;
    quality: string | null;
  }>;
  stateEvents: Array<{
    id: string;
    occurredAtUtc: string;
    stateProperty: string;
    previousValue: string | null;
    newValue: string | null;
    eventSource: string;
  }>;
} {
  const points = 24;
  const now = Date.now();
  const telemetry = [];
  for (let i = 0; i < points; i++) {
    const recordedAtUtc = new Date(now - (points - 1 - i) * 3_600_000).toISOString();
    const { numericValue, textValue, boolValue, unit } = telemetrySampleValue(capability);
    telemetry.push({
      id: mockGuid(i + 1),
      recordedAtUtc,
      metricName: capability,
      numericValue,
      textValue,
      boolValue,
      unit,
      quality: null,
    });
  }

  return {
    deviceId: mockGuid(0xaa),
    fromUtc: new Date(now - (points - 1) * 3_600_000).toISOString(),
    toUtc: new Date(now).toISOString(),
    telemetry,
    stateEvents: [],
  };
}
