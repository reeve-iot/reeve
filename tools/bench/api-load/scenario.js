import http from 'k6/http';
import exec from 'k6/execution';

const BASE_URL = __ENV.BASE_URL;
const PAT = __ENV.REEVE_PAT;
if (!BASE_URL || !PAT) {
  throw new Error('BASE_URL and REEVE_PAT are required');
}

const required = (name) => {
  const value = __ENV[name];
  if (!value) {
    throw new Error(`${name} is required`);
  }
  return value;
};

const PERF_SWITCH = required('PERF_SWITCH_ID');
const PERF_SWITCH_COMMAND_KEY = 'switch.channels[0].isOn';
const FIXED_DEVICES = required('FIXED_DEVICE_IDS').split(',').map((id) => id.trim()).filter(Boolean);
if (FIXED_DEVICES.length !== 5) {
  throw new Error('FIXED_DEVICE_IDS must hold five comma-separated device ids');
}
const HISTORY_SENSOR = {
  deviceId: required('HISTORY_DEVICE_ID'),
  metricName: __ENV.HISTORY_METRIC || 'sensor.temperature',
};
const CHART_SERIES = {
  deviceId: required('CHART_DEVICE_ID'),
  metricName: __ENV.CHART_METRIC || 'sensor.temperature',
};
const PHASE_MINUTES = Number(__ENV.PHASE_MINUTES || 10);
if (Number.isNaN(PHASE_MINUTES) || PHASE_MINUTES <= 0) {
  throw new Error('PHASE_MINUTES must be a positive number');
}

const HOUR_MS = 3600 * 1000;
const headers = { Authorization: `Bearer ${PAT}` };
const jsonHeaders = { ...headers, 'Content-Type': 'application/json' };

const READ_MIX = [
  () => http.get(`${BASE_URL}/api/home`, { headers, tags: { name: 'home' } }),
  () => http.get(`${BASE_URL}/api/devices`, { headers, tags: { name: 'devices' } }),
  (i) => http.get(`${BASE_URL}/api/devices/${FIXED_DEVICES[Math.floor(i / 7) % FIXED_DEVICES.length]}`,
    { headers, tags: { name: 'device' } }),
  () => {
    const to = new Date();
    const from = new Date(to.getTime() - 24 * HOUR_MS);
    const query = `metricName=${HISTORY_SENSOR.metricName}&fromUtc=${from.toISOString()}&toUtc=${to.toISOString()}`;
    return http.get(`${BASE_URL}/api/devices/${HISTORY_SENSOR.deviceId}/history?${query}`,
      { headers, tags: { name: 'history' } });
  },
  () => {
    const to = new Date();
    const from = new Date(to.getTime() - 7 * 24 * HOUR_MS);
    const body = JSON.stringify({ fromUtc: from.toISOString(), toUtc: to.toISOString(), series: [CHART_SERIES] });
    return http.post(`${BASE_URL}/api/analytics/chart`, body, { headers: jsonHeaders, tags: { name: 'chart' } });
  },
  () => http.get(`${BASE_URL}/api/dashboards/personal`, { headers, tags: { name: 'dashboards' } }),
  () => http.get(`${BASE_URL}/api/automations`, { headers, tags: { name: 'automations' } }),
];

const readNames = ['home', 'devices', 'device', 'history', 'chart', 'dashboards', 'automations'];
const thresholds = {
  http_req_failed: [{ threshold: 'rate<0.01', abortOnFail: true, delayAbortEval: '1m' }],
};
for (const scenario of ['read20', 'read50', 'command', 'commandReads']) {
  thresholds[`http_req_duration{scenario:${scenario}}`] = ['p(95)<2000'];
  thresholds[`http_req_failed{scenario:${scenario}}`] = ['rate<0.01'];
}
for (const scenario of ['read20', 'read50']) {
  for (const name of readNames) {
    thresholds[`http_req_duration{scenario:${scenario},name:${name}}`] = ['p(95)<2000'];
  }
}

const arrival = (rate, startTime, exec) => ({
  executor: 'constant-arrival-rate',
  rate,
  timeUnit: '1s',
  duration: `${PHASE_MINUTES}m`,
  startTime,
  preAllocatedVUs: Math.max(4, rate * 2),
  maxVUs: rate * 10,
  exec,
});

export const options = {
  scenarios: {
    read20: arrival(20, '0s', 'readMix'),
    read50: arrival(50, `${PHASE_MINUTES}m`, 'readMix'),
    command: arrival(5, `${2 * PHASE_MINUTES}m`, 'command'),
    commandReads: arrival(2, `${2 * PHASE_MINUTES}m`, 'commandRead'),
  },
  thresholds,
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(90)', 'p(95)', 'p(99)'],
  discardResponseBodies: true,
};

export function readMix() {
  const i = exec.scenario.iterationInTest;
  READ_MIX[i % READ_MIX.length](i);
}

export function command() {
  const isOn = exec.scenario.iterationInTest % 2 === 0;
  const body = JSON.stringify({
    deviceType: 'Switch',
    values: [{ key: PERF_SWITCH_COMMAND_KEY, kind: 'Toggle', boolValue: isOn }],
  });
  http.post(`${BASE_URL}/api/devices/${PERF_SWITCH}/canonical-commands`, body,
    { headers: jsonHeaders, tags: { name: 'command' } });
}

export function commandRead() {
  http.get(`${BASE_URL}/api/devices/${PERF_SWITCH}`, { headers, tags: { name: 'perf-switch' } });
}

export function handleSummary(data) {
  return {
    stdout: `\n===K6-SUMMARY-BEGIN===\n${JSON.stringify(data)}\n===K6-SUMMARY-END===\n`,
  };
}
