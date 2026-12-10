function randInt(min: number, max: number): number {
  return Math.floor(min + Math.random() * (max - min + 1));
}

function randFloat(min: number, max: number, dp = 1): number {
  return Number((min + Math.random() * (max - min)).toFixed(dp));
}

function pick<T>(arr: readonly T[]): T {
  return arr[Math.floor(Math.random() * arr.length)];
}

export function generateMockState(capability: string): unknown {
  const key = capability.toLowerCase();
  const leaf = key.includes('.') ? key.slice(key.lastIndexOf('.') + 1) : key;

  if (key.includes('media') || key.includes('player')) {
    if (leaf.includes('title')) return pick(['Midnight City', 'Bohemian Rhapsody', 'Redbone', 'Teardrop']);
    if (leaf.includes('artist')) return pick(['M83', 'Queen', 'Childish Gambino', 'Massive Attack']);
    if (leaf.includes('album')) return pick(['Hurry Up, We’re Dreaming', 'A Night at the Opera']);
    if (leaf.includes('volume')) return randInt(0, 100);
    if (leaf.includes('duration')) return randInt(120, 320);
    if (leaf.includes('position')) return randInt(0, 120);
    if (leaf.includes('state')) return pick(['playing', 'paused', 'idle']);
  }

  if (leaf.includes('brightness')) return randInt(0, 254);
  if (leaf === 'color_temp' || leaf.includes('colortemperature')) return randInt(150, 500);
  if (leaf === 'color') {
    return { r: randInt(0, 255), g: randInt(0, 255), b: randInt(0, 255) };
  }

  if (leaf === 'power') return randFloat(0, 3500, 1);
  if (leaf === 'energy') return randFloat(0, 5000, 2);
  if (leaf === 'voltage') return randFloat(225, 245, 1);
  if (leaf === 'current') return randFloat(0, 16, 2);

  if (leaf.includes('temperature') || leaf === 'local_temperature') return randFloat(18, 24, 1);
  if (leaf.includes('humidity')) return randInt(30, 70);
  if (leaf === 'co2') return randInt(400, 1200);
  if (leaf.includes('pm25') || leaf === 'pm2.5') return randInt(0, 60);
  if (leaf.includes('battery')) return randInt(0, 100);
  if (leaf.includes('mode')) return pick(['heat', 'cool', 'auto', 'off']);

  if (leaf.includes('position')) return randInt(0, 100);
  if (leaf.includes('tilt')) return randInt(0, 90);

  if (key.includes('alarm')) return pick(['disarmed', 'armed_home', 'armed_away', 'triggered']);
  if (key.includes('cover')) return pick(['OPEN', 'CLOSE', 'STOP']);
  if (leaf.includes('lock')) return pick(['LOCK', 'UNLOCK']);

  if (
    leaf.includes('motion') || leaf.includes('occupancy') || leaf.includes('presence') ||
    leaf.includes('contact') || leaf.includes('smoke') || leaf.includes('gas') ||
    leaf.includes('leak') || leaf.includes('water') || leaf.includes('tamper') ||
    leaf.includes('detected')
  ) {
    return Math.random() > 0.7;
  }

  if (leaf === 'state') return pick(['ON', 'OFF']);
  if (leaf.includes('ison') || leaf === 'on') return Math.random() > 0.5;

  return randFloat(0, 100, 1);
}

function mockGuid(seed: number): string {
  const hex = (seed >>> 0).toString(16).padStart(12, '0').slice(-12);
  return `00000000-0000-4000-8000-${hex}`;
}

function telemetrySampleValue(capability: string): {
  numericValue: number | null;
  textValue: string | null;
  boolValue: boolean | null;
  unit: string | null;
} {
  const raw = generateMockState(capability);
  if (typeof raw === 'number') {
    const key = capability.toLowerCase();
    const unit =
      key.includes('power') ? 'W' :
      key.includes('energy') ? 'kWh' :
      key.includes('voltage') ? 'V' :
      key.includes('current') ? 'A' :
      key.includes('temperature') ? '°C' :
      key.includes('humidity') ? '%' :
      key.includes('co2') ? 'ppm' :
      key.includes('position') || key.includes('brightness') ? '%' :
      null;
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
