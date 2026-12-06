(function() {
  const pendingRequests = new Map();
  let configCallback = null;
  const subscriptions = new Map();

  window.addEventListener('message', (event) => {
    if (event.source !== window.parent) return;
    const { type, requestId, payload, error } = event.data;

    if (type === 'widget:config') {
      if (configCallback) configCallback(payload);
    } else if (type === 'widget:data-update') {
      const { deviceId, capability, state } = payload;
      const key = `${deviceId}:${capability}`;
      if (subscriptions.has(key)) {
        subscriptions.get(key).forEach(cb => cb(state));
      }
    } else if (requestId && pendingRequests.has(requestId)) {
      const { resolve, reject } = pendingRequests.get(requestId);
      pendingRequests.delete(requestId);
      if (error) {
        reject(error);
      } else {
        resolve(payload);
      }
    }
  });

  function sendRequest(type, payload) {
    const requestId = crypto.randomUUID();
    return new Promise((resolve, reject) => {
      pendingRequests.set(requestId, { resolve, reject });
      window.parent.postMessage({ type, requestId, payload }, '*');
    });
  }

  window.ReeveWidgetSDK = {
    onConfig(callback) {
      configCallback = callback;
      window.parent.postMessage({ type: 'widget:ready' }, '*');
    },
    subscribe(deviceId, capability, cb) {
      const key = `${deviceId}:${capability}`;
      if (!subscriptions.has(key)) {
        subscriptions.set(key, []);
        window.parent.postMessage({ type: 'widget:subscribe', payload: { deviceId, capability } }, '*');
      }
      subscriptions.get(key).push(cb);
    },
    callAction(deviceId, action, params) {
      return sendRequest('widget:call-action', { deviceId, action, params });
    },
    queryHistory(deviceId, capability, range) {
      return sendRequest('widget:query-history', { deviceId, capability, range });
    },
    log(level, message) {
      window.parent.postMessage({ type: 'widget:log', payload: { level, message } }, '*');
    },
  };

  const resizeObserver = new ResizeObserver((entries) => {
    for (const entry of entries) {
      const { width, height } = entry.contentRect;
      window.parent.postMessage({ type: 'widget:resize', payload: { width, height } }, '*');
    }
  });

  if (document.body) {
    resizeObserver.observe(document.body);
  } else {
    window.addEventListener('DOMContentLoaded', () => {
      resizeObserver.observe(document.body);
    });
  }
})();
