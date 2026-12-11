{{/*
Expand the name of the chart.
*/}}
{{- define "reeve.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Create a default fully qualified app name.
*/}}
{{- define "reeve.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{/*
The backend's ClusterIP Service name: the ingress, the matter-bridge and the gateway URL the workloads
library builds for adapter pods all dial it, so they take it from here rather than spell it.
*/}}
{{- define "reeve.backend.serviceName" -}}
{{ include "reeve.fullname" . }}-backend
{{- end }}

{{/* Prometheus scraping is enabled explicitly or when this chart configures a ServiceMonitor. */}}
{{- define "reeve.prometheusScrapeEnabled" -}}
{{- or .Values.metrics.prometheusEnabled (and .Values.prometheus.enabled .Values.prometheus.serviceMonitor.enabled) -}}
{{- end }}

{{/*
The image reference of one of the chart's own images (an image.* or adapters.*.image block): repository@digest when a
digest is set, else repository:tag, where an empty tag falls back to defaultTag (the chart appVersion for the backend
and frontend). A malformed digest fails the render instead of a pull.
*/}}
{{- define "reeve.image" -}}
{{- if .digest -}}
{{- if not (regexMatch "^sha256:[0-9a-f]{64}$" (toString .digest)) -}}
{{- fail (printf "image digest %q for %s must read sha256:<64 hex characters>" (toString .digest) .repository) -}}
{{- end -}}
{{- printf "%s@%s" .repository .digest -}}
{{- else -}}
{{- printf "%s:%s" .repository (.tag | default .defaultTag) -}}
{{- end -}}
{{- end }}

{{/*
Create chart name and version as used by the chart label.
*/}}
{{- define "reeve.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Common labels
*/}}
{{- define "reeve.labels" -}}
helm.sh/chart: {{ include "reeve.chart" . }}
{{ include "reeve.selectorLabels" . }}
{{- if .Chart.AppVersion }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
Selector labels
*/}}
{{- define "reeve.selectorLabels" -}}
app.kubernetes.io/name: {{ include "reeve.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
Create the name of the service account to use
*/}}
{{- define "reeve.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "reeve.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{- define "reeve.backend.migrationServiceAccountName" -}}
{{- if .Values.databaseMigration.serviceAccountName }}{{ .Values.databaseMigration.serviceAccountName }}{{- else }}{{ printf "%s-db-migrate" (include "reeve.fullname" .) | trunc 63 | trimSuffix "-" }}{{- end }}
{{- end }}

{{/*
Resolve the effective custom-plugin storage mode: ephemeral | perReplica, or empty when the plugin volume is off.
*/}}
{{- define "reeve.plugins.mode" -}}
{{- $p := .Values.persistence.plugins -}}
{{- $p.mode -}}
{{- end }}

{{/*
Whether the backend runs as a cluster: the operator's coordination.clustered, else more than one replica. Prints
"true" or nothing.
*/}}
{{- define "reeve.backend.clustered" -}}
{{- $clustered := gt (int .Values.replicaCount) 1 -}}
{{- if not (kindIs "invalid" .Values.coordination.clustered) -}}
{{- $clustered = .Values.coordination.clustered -}}
{{- end -}}
{{- if $clustered -}}true{{- end -}}
{{- end }}

{{/*
Validate the resolved plugin storage mode and the replica invariants. Invoked at the top of
every backend workload template so the guard fires regardless of which workload renders.
*/}}
{{- define "reeve.plugins.validateMode" -}}
{{- $p := .Values.persistence.plugins -}}
{{- $mode := include "reeve.plugins.mode" . -}}
{{- if and $mode (not (or (eq $mode "ephemeral") (eq $mode "perReplica"))) -}}
{{- fail (printf "persistence.plugins.mode=%q is invalid. Must be one of: ephemeral, perReplica." $mode) -}}
{{- end -}}
{{- if and $p.enabled (not $mode) -}}
{{- fail "persistence.plugins.enabled=true requires persistence.plugins.mode: perReplica (each replica gets its own ReadWriteOnce PVC) or ephemeral (each replica gets its own emptyDir; the backend self-heals installed plugins on boot)." -}}
{{- end -}}
{{- if and (eq $mode "perReplica") (not $p.enabled) -}}
{{- fail "persistence.plugins.mode=perReplica requires persistence.plugins.enabled=true — perReplica provisions a per-replica ReadWriteOnce PVC via the StatefulSet volumeClaimTemplates and has no volume to attach otherwise." -}}
{{- end -}}
{{- $clustered := not (empty (include "reeve.backend.clustered" .)) -}}
{{- if and (eq $mode "perReplica") (gt (int .Values.replicaCount) 1) (not $clustered) -}}
{{- fail "perReplica with replicaCount > 1 requires coordination.clustered=true: the StatefulSet rolling upgrade can overlap unclustered backends. Scale to one replica or enable clustering before upgrading." -}}
{{- end -}}
{{- end }}

{{- define "reeve.errorReporting.validate" -}}
{{- range $side := list "backend" "frontend" -}}
{{- $target := index $.Values.errorReporting $side -}}
{{- if and $target.enabled (not $target.dsn) -}}
{{- fail (printf "errorReporting.%s.enabled needs errorReporting.%s.dsn." $side $side) -}}
{{- end -}}
{{- end -}}
{{- end }}

{{- /* TCP port of the backend DSN host, for the NetworkPolicy egress rule. */ -}}
{{- define "reeve.errorReporting.backendPort" -}}
{{- $url := urlParse .Values.errorReporting.backend.dsn -}}
{{- $hostPort := splitList ":" $url.host -}}
{{- if gt (len $hostPort) 1 -}}{{ last $hostPort }}{{- else if eq $url.scheme "http" -}}80{{- else -}}443{{- end -}}
{{- end }}

{{- define "reeve.redis.validateMode" -}}
{{- if and .Values.redis.builtin.enabled .Values.redis.external.enabled -}}
{{- fail "Redis mode is ambiguous: enable only one of redis.builtin.enabled or redis.external.enabled." -}}
{{- end -}}
{{- if not (or .Values.redis.builtin.enabled .Values.redis.external.enabled) -}}
{{- fail "Redis is required: configure redis.builtin.enabled=true or redis.external.enabled=true." -}}
{{- end -}}
{{- end }}

{{- define "reeve.backend.validateShutdownBudget" -}}
{{- /* Through wholeNumber, so a number either side refuses fails the render instead of the pod, and so a
       non-numeric one cannot read as 0 and slip past the gap below. */ -}}
{{- $timeout := include "reeve.backend.shutdownTimeoutSeconds" . | int -}}
{{- /* The kubelet counts the grace period from the stop, the preStop sleep included, and the host's window only
       starts when the sleep ends: every check below is against what is left after it. */ -}}
{{- $sleep := include "reeve.backend.preStopSleepSeconds" . | int -}}
{{- $grace := sub (include "reeve.backend.shutdownGracePeriodSeconds" . | int) $sleep -}}
{{- if lt (sub $grace $timeout) 10 -}}
{{- fail (printf "backend.shutdown.gracePeriodSeconds less backend.shutdown.preStopSleepSeconds (%d) must exceed backend.shutdown.timeoutSeconds (%d) by at least 10s: the host gives its hosted services the timeout to stop once the preStop sleep ends and the kubelet kills the pod at the grace period, so a durable-sleep walk that begins saving at the timeout needs room to land. Raise gracePeriodSeconds or lower timeoutSeconds." $grace $timeout) -}}
{{- end -}}
{{- /* The frontend image's nginx reads for 120 s, so a larger declared value would overstate the real hop. */ -}}
{{- if gt (include "reeve.cluster.seconds" (dict "root" . "key" "proxyReadTimeoutSeconds") | int) 120 -}}
{{- fail "cluster.proxyReadTimeoutSeconds must not exceed 120: the frontend nginx and the Compose balancer read for 120 s, so a larger value would let the library size its budgets past the real hop. Lower it, or rebuild the frontend image with a longer proxy_read_timeout first." -}}
{{- end -}}
{{- /* The library's rule: a draining replica waits out a request already in flight at a proxy's read timeout. */ -}}
{{- $library := add (include "reeve.cluster.seconds" (dict "root" . "key" "stopBudgetSeconds") | int) (include "reeve.cluster.seconds" (dict "root" . "key" "proxyReadTimeoutSeconds") | int) (mul 2 (include "reeve.cluster.seconds" (dict "root" . "key" "renewTimeoutSeconds") | int)) -}}
{{- /* The host's member-request dispatcher drains first, for 5/16 of the timeout (a quarter, then a sixteenth to cancel), rounded up. */ -}}
{{- $dispatcher := div (add (mul 5 (int $timeout)) 15) 16 -}}
{{- $drain := add $library $dispatcher -}}
{{- if le $grace $drain -}}
{{- fail (printf "backend.shutdown.gracePeriodSeconds less backend.shutdown.preStopSleepSeconds (%d) must exceed cluster.stopBudgetSeconds + cluster.proxyReadTimeoutSeconds + 2 x cluster.renewTimeoutSeconds (%d) plus the member-request drain, 5/16 of backend.shutdown.timeoutSeconds (%d), %d in all: a replica that is stopping first finishes the requests it took from peers and then answers the requests it holds, and the kubelet would kill it first. Raise gracePeriodSeconds." $grace $library $dispatcher $drain) -}}
{{- end -}}
{{- if lt (int $timeout) (int $drain) -}}
{{- fail (printf "backend.shutdown.timeoutSeconds (%d) must be at least cluster.stopBudgetSeconds + cluster.proxyReadTimeoutSeconds + 2 x cluster.renewTimeoutSeconds (%d) plus the member-request drain, 5/16 of itself (%d), %d in all: the host would stop before the drain does. Raise timeoutSeconds." $timeout $library $dispatcher $drain) -}}
{{- end -}}
{{- end }}

{{/*
One cluster timing in whole seconds (1-3600), read through wholeNumber so a bad value fails the render.
*/}}
{{- define "reeve.cluster.seconds" -}}
{{- include "reeve.wholeNumber" (dict "key" (printf "cluster.%s" .key) "value" (index .root.Values.cluster .key) "min" 1 "max" 3600 "authority" "the chart accepts") -}}
{{- end }}

{{/*
The Cluster__* variables of the backend. A TimeSpan binds as hh:mm:ss; a bare number would be read as days.
*/}}
{{- define "reeve.cluster.env" -}}
{{- $root := . -}}
{{- range $opt, $key := dict "LeaseTtl" "leaseTtlSeconds" "SafetyMargin" "safetyMarginSeconds" "StopBudget" "stopBudgetSeconds" "RenewTimeout" "renewTimeoutSeconds" "RenewInterval" "renewIntervalSeconds" "ReconcileTimeout" "reconcileTimeoutSeconds" "ProxyReadTimeout" "proxyReadTimeoutSeconds" "ActionTimeBudget" "actionTimeBudgetSeconds" }}
{{- $n := include "reeve.cluster.seconds" (dict "root" $root "key" $key) | int }}
- name: Cluster__{{ $opt }}
  value: {{ printf "%02d:%02d:%02d" (div $n 3600) (mod (div $n 60) 60) (mod $n 60) | quote }}
{{- end }}
- name: Cluster__CheckSynchronousReplication
  value: {{ .Values.cluster.checkSynchronousReplication | quote }}
{{- end }}

{{/*
The host's own stop window, 5-600 as HostingOptions declares it. One definition each, because the guard and the
thing rendered have to be the same number, read the same way.
*/}}
{{- define "reeve.backend.shutdownTimeoutSeconds" -}}
{{- include "reeve.wholeNumber" (dict "key" "backend.shutdown.timeoutSeconds" "value" .Values.backend.shutdown.timeoutSeconds "min" 5 "max" 600) -}}
{{- end }}

{{/*
The kubelet's kill deadline. Both bounds are the chart's, not the backend's: nothing in the backend reads this.
An hour is where a pod stops being slow and starts being stuck. The floor of 15 is what the gap guard's own
message would otherwise be for — it names the stop window, which an operator setting only this one did not touch.
*/}}
{{- define "reeve.backend.shutdownGracePeriodSeconds" -}}
{{- include "reeve.wholeNumber" (dict "key" "backend.shutdown.gracePeriodSeconds" "value" .Values.backend.shutdown.gracePeriodSeconds "min" 15 "max" 3600 "authority" "the chart accepts") -}}
{{- end }}

{{/*
How long the backend container waits in preStop before it gets SIGTERM, so the gateway stops routing to a stopping
pod before the pod stops accepting: the endpoint removal and the signal start together, and the proxy learns of
the removal later. A native sleep action, no shell in the image needed. 0 renders no preStop.
*/}}
{{- define "reeve.backend.preStopSleepSeconds" -}}
{{- include "reeve.wholeNumber" (dict "key" "backend.shutdown.preStopSleepSeconds" "value" .Values.backend.shutdown.preStopSleepSeconds "min" 0 "max" 60 "authority" "the chart accepts") -}}
{{- end }}

{{/*
The WebAuthn Relying Party identifier: an explicit authentication.webAuthn.rpId, else the operator's
declared ingress host — NEVER a request Host header, which would be RP-ID confusion — else empty.
*/}}
{{- define "reeve.webAuthnRpId" -}}
{{- $explicit := .Values.authentication.webAuthn.rpId | default "" -}}
{{- if $explicit -}}
{{- $explicit -}}
{{- else if .Values.ingress.enabled -}}
{{- $host := (index .Values.ingress.hosts 0).host | default "" -}}
{{- $isIpv4 := regexMatch "^[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+$" $host -}}
{{- $isPrivate := or (hasSuffix ".local" $host) (hasSuffix ".lan" $host) (hasSuffix ".internal" $host) (hasSuffix ".home.arpa" $host) (not (contains "." $host)) -}}
{{- if and $host (not $isIpv4) (not $isPrivate) -}}
{{- $host -}}
{{- end -}}
{{- end -}}
{{- end }}

{{/*
The backend pod spec — the entire `template:` block shared by the backend Deployment and StatefulSet.
MUST be invoked with the ROOT context `.` (for `$.Template.BasePath`) and `nindent 2` at the call site.
*/}}
{{- define "reeve.backend.podSpec" -}}
{{- $_ := include "reeve.defaultPool.validate" . -}}
{{- $_ := include "reeve.secrets.validateSources" . -}}
{{- $mode := include "reeve.plugins.mode" . -}}
{{- $defaultPoolSidecar := eq (include "reeve.defaultPool.mode" .) "sidecar" -}}
template:
  metadata:
    annotations:
      checksum/config: {{ include (print $.Template.BasePath "/configmap.yaml") . | sha256sum }}
      checksum/secret: {{ include (print $.Template.BasePath "/secret.yaml") . | sha256sum }}
      {{- with .Values.podAnnotations }}
      {{- toYaml . | nindent 6 }}
      {{- end }}
    labels:
      {{- include "reeve.selectorLabels" . | nindent 6 }}
      app.kubernetes.io/component: backend
  spec:
    {{- with .Values.imagePullSecrets }}
    imagePullSecrets:
      {{- toYaml . | nindent 6 }}
    {{- end }}
    {{- with .Values.podSecurityContext }}
    securityContext:
      {{- toYaml . | nindent 6 }}
    {{- end }}
    serviceAccountName: {{ include "reeve.serviceAccountName" . }}
    {{- /* No container of the pod gets the account's token from the platform: the backend container mounts it from
           the projected volume below, and a sidecar that runs plugins mounts none. */}}
    automountServiceAccountToken: false
    terminationGracePeriodSeconds: {{ include "reeve.backend.shutdownGracePeriodSeconds" . }}
    {{- $waitForRedis := or .Values.redis.builtin.enabled .Values.redis.external.enabled }}
    initContainers:
      - name: wait-for-postgres
        image: {{ .Values.postgresql.waitImage | quote }}
        {{- if .Values.postgresql.external.useCnpgSecret }}
        command: ['sh', '-c', 'until nc -z "$DB_HOST" "$DB_PORT"; do echo waiting for postgres; sleep 2; done']
        env:
          {{- include "reeve.postgresql.cnpgEnv" . | nindent 10 }}
        {{- else }}
        command: ['sh', '-c', 'until nc -z {{ .Values.postgresql.external.host }} {{ include "reeve.postgresql.port" . }}; do echo waiting for postgres; sleep 2; done']
        {{- end }}
      {{- if $waitForRedis }}
      {{- include "reeve.redis.waitInitContainer" . | nindent 6 }}
      {{- end }}
      {{- if $defaultPoolSidecar }}
      {{- /* A native sidecar: it starts before the backend container and stops after it. It has no probe, and its
             container does not exit with the pool process. */}}
      {{- include "reeve.defaultPool.container" . | nindent 6 }}
      {{- end }}
    containers:
      - name: backend
        {{- with .Values.securityContext }}
        securityContext:
          {{- toYaml . | nindent 10 }}
        {{- end }}
        image: {{ include "reeve.image" (merge (dict "defaultTag" .Chart.AppVersion) .Values.image.backend) | quote }}
        imagePullPolicy: {{ .Values.image.backend.pullPolicy }}
        {{- with include "reeve.backend.preStopSleepSeconds" . | int }}
        lifecycle:
          preStop:
            sleep:
              seconds: {{ . }}
        {{- end }}
        ports:
          - name: http
            containerPort: 8080
            protocol: TCP
        {{- if .Values.startupProbe.enabled }}
        startupProbe:
          httpGet:
            path: {{ .Values.startupProbe.path }}
            port: http
          initialDelaySeconds: {{ .Values.startupProbe.initialDelaySeconds }}
          periodSeconds: {{ .Values.startupProbe.periodSeconds }}
          timeoutSeconds: {{ .Values.startupProbe.timeoutSeconds }}
          failureThreshold: {{ .Values.startupProbe.failureThreshold }}
        {{- end }}
        {{- if .Values.livenessProbe.enabled }}
        livenessProbe:
          httpGet:
            path: {{ .Values.livenessProbe.path }}
            port: http
          initialDelaySeconds: {{ .Values.livenessProbe.initialDelaySeconds }}
          periodSeconds: {{ .Values.livenessProbe.periodSeconds }}
          timeoutSeconds: {{ .Values.livenessProbe.timeoutSeconds }}
          failureThreshold: {{ .Values.livenessProbe.failureThreshold }}
        {{- end }}
        {{- if .Values.readinessProbe.enabled }}
        readinessProbe:
          httpGet:
            path: {{ .Values.readinessProbe.path }}
            port: http
          initialDelaySeconds: {{ .Values.readinessProbe.initialDelaySeconds }}
          periodSeconds: {{ .Values.readinessProbe.periodSeconds }}
          timeoutSeconds: {{ .Values.readinessProbe.timeoutSeconds }}
          failureThreshold: {{ .Values.readinessProbe.failureThreshold }}
        {{- end }}
        env:
          - name: ASPNETCORE_ENVIRONMENT
            value: Production
          - name: ASPNETCORE_URLS
            value: http://+:8080
          {{- if .Values.postgresql.external.useCnpgSecret }}
          {{- include "reeve.postgresql.cnpgEnv" . | nindent 10 }}
          {{- end }}
          {{- include "reeve.backend.hostSecretEnv" (dict "root" . "serving" true) | trim | nindent 10 }}
          {{- if include "reeve.redis.passwordEnabled" . }}
          - name: Redis__Password_FILE
            value: {{ include "reeve.redis.passwordFile" . | quote }}
          {{- end }}
          - name: ConnectionStrings__PrimaryDatabase
            value: "{{ include "reeve.postgresql.connectionString" . | trim }}"
          {{- if .Values.postgresql.external.readReplica.enabled }}
          {{- if .Values.postgresql.external.useCnpgSecret }}
          {{- include "reeve.postgresql.replicaEnv" . | nindent 10 }}
          {{- end }}
          - name: ConnectionStrings__ReplicaDatabase
            value: "{{ include "reeve.postgresql.replicaConnectionString" . | trim }}"
          {{- end }}
          {{- if or .Values.redis.external.enabled .Values.redis.builtin.enabled }}
          - name: Redis__ConnectionString
            value: "{{ include "reeve.redis.connectionString" . }}"
          {{- end }}
          - name: BootstrapAdmin__UserName
            valueFrom:
              configMapKeyRef:
                name: {{ include "reeve.fullname" . }}-config
                key: bootstrap.username
          - name: BootstrapAdmin__DisplayName
            valueFrom:
              configMapKeyRef:
                name: {{ include "reeve.fullname" . }}-config
                key: bootstrap.displayname
          - name: BootstrapAdmin__Email
            valueFrom:
              configMapKeyRef:
                name: {{ include "reeve.fullname" . }}-config
                key: bootstrap.email
          {{- if .Values.adapters.matterBridge.enabled }}
          {{- /* Matter-bridge sidecar: the backend reads the SAME raw rwt_ token the Deployment mounts
                 and idempotently SEEDS its hash at boot (only the hash is persisted). */}}
          - name: MatterBridge__WorkloadToken_FILE
            value: {{ include "reeve.matterBridge.tokenFile" . | quote }}
          {{- end }}
          - name: Database__Startup__RunMigrationsOnStartup
            value: "{{ .Values.databaseMigration.runMigrationsOnStartup }}"
          {{- /* OIDC identity providers are configured at runtime via the DB/admin API, not static
                 config. CallbackBaseUrl MUST be the externally reachable app URL (default localhost). */}}
          - name: Authentication__Oidc__CallbackBaseUrl
            value: {{ .Values.authentication.oidc.callbackBaseUrl | quote }}
          - name: Authentication__Oidc__AllowInsecureMetadata
            value: "{{ .Values.authentication.oidc.allowInsecureMetadata }}"
          - name: Authentication__Oidc__AllowPrivateMetadata
            value: "{{ .Values.authentication.oidc.allowPrivateMetadata }}"
          {{- /* JWT access/refresh token lifetimes. Injected as real env so operators can tune them;
                 the signing key is the secret injected above, these are plain ints. */}}
          - name: Authentication__Jwt__AccessTokenLifetimeMinutes
            value: {{ .Values.authentication.jwt.accessTokenLifetimeMinutes | quote }}
          - name: Authentication__Jwt__RefreshTokenLifetimeDays
            value: {{ .Values.authentication.jwt.refreshTokenLifetimeDays | quote }}
          {{- /* WebAuthn / FIDO2, rendered only when an RpId is resolvable; no RpId leaves the endpoints
                 answering 503 webauthn_not_configured. The backend derives origins, so write none here. */}}
          {{- $webAuthnRpId := include "reeve.webAuthnRpId" . }}
          {{- if $webAuthnRpId }}
          - name: Authentication__WebAuthn__RpId
            value: {{ $webAuthnRpId | quote }}
          - name: Authentication__WebAuthn__RpName
            value: {{ .Values.authentication.webAuthn.rpName | quote }}
          - name: Authentication__WebAuthn__ResidentKeyRequirement
            value: {{ .Values.authentication.webAuthn.residentKeyRequirement | quote }}
          {{- range $i, $origin := .Values.authentication.webAuthn.allowedOrigins }}
          - name: Authentication__WebAuthn__AllowedOrigins__{{ $i }}
            value: {{ $origin | quote }}
          {{- end }}
          {{- end }}
          {{- /* The directory of managed configuration files (Managed:Directory). The egress allowlist is
                 declared there, as the Egress section of a file, not as chart values. */}}
          {{- with include "reeve.managed.directory" . }}
          - name: Managed__Directory
            value: {{ . | quote }}
          {{- end }}
          {{- /* SSRF egress guard timeouts. */}}
          {{- with .Values.ssrfGuard.connectTimeout }}
          - name: SsrfGuard__ConnectTimeout
            value: {{ . | quote }}
          {{- end }}
          {{- with .Values.ssrfGuard.requestTimeout }}
          - name: SsrfGuard__RequestTimeout
            value: {{ . | quote }}
          {{- end }}
          {{- range $i, $origin := .Values.cors.allowedOrigins }}
          - name: Cors__AllowedOrigins__{{ $i }}
            value: {{ $origin | quote }}
          {{- end }}
          {{- /* Emit the setting in both directions so chart values override the backend default. */}}
          - name: Metrics__PrometheusEnabled
            value: {{ include "reeve.prometheusScrapeEnabled" . | quote }}
          {{- if eq (include "reeve.prometheusScrapeEnabled" .) "true" }}
          {{- if include "reeve.metrics.bearerTokenEnabled" . }}
          - name: Metrics__BearerToken_FILE
            value: {{ include "reeve.metrics.bearerTokenFile" . | quote }}
          {{- end }}
          {{- end }}
          - name: OpenTelemetry__MetricsEndpoint
            value: {{ .Values.observability.metrics.endpoint | quote }}
          - name: OpenTelemetry__TracesEndpoint
            value: {{ .Values.observability.traces.endpoint | quote }}
          {{- with .Values.errorReporting }}
          {{- if or .backend.enabled .frontend.enabled }}
          - name: ErrorReporting__Environment
            value: {{ .environment | quote }}
          {{- end }}
          {{- if .backend.enabled }}
          - name: ErrorReporting__Backend__Enabled
            value: "true"
          - name: ErrorReporting__Backend__Dsn
            value: {{ .backend.dsn | quote }}
          {{- end }}
          {{- if .frontend.enabled }}
          - name: ErrorReporting__Frontend__Enabled
            value: "true"
          - name: ErrorReporting__Frontend__Dsn
            value: {{ .frontend.dsn | quote }}
          {{- with .frontend.tunnel }}
          - name: ErrorReporting__Frontend__Tunnel
            value: {{ . | quote }}
          {{- end }}
          {{- end }}
          {{- end }}
          {{- $clustered := not (empty (include "reeve.backend.clustered" .)) }}
          - name: Coordination__Clustered
            value: {{ $clustered | quote }}
          {{- /* This pod's own address, before every variable that refers to it: a $(VAR) reference expands only
                 from a variable earlier in the list. */}}
          - name: REEVE_POD_IP
            valueFrom:
              fieldRef:
                fieldPath: status.podIP
          {{- if $defaultPoolSidecar }}
          {{- /* The default pool connects as every pool that connects, so the backend launches none. */}}
          - name: Plugins__Pools__Default__Launch
            value: "None"
          - name: Plugins__Pools__Default__Token_FILE
            value: {{ include "reeve.defaultPool.backendTokenFile" . | quote }}
          {{- end }}
          {{- if .Values.pools }}
          {{- /* The proxy the pools of this chart reach the network through: the pool is told the port. With the
                 default pool in this pod the pools reach it on the pod's own address. */}}
          - name: Plugins__Pools__EgressProxy__ListenAddress
            value: "0.0.0.0"
          - name: Plugins__Pools__EgressProxy__Port
            value: {{ include "reeve.pools.egressPort" . | quote }}
          - name: Plugins__Pools__EgressProxy__AdvertisedHost
            value: {{ if $defaultPoolSidecar }}"$(REEVE_POD_IP)"{{ else }}{{ include "reeve.backend.serviceName" . | quote }}{{ end }}
          {{- else if $defaultPoolSidecar }}
          {{- /* Only the sidecar of this pod reaches the proxy, so it listens on the loopback address. */}}
          - name: Plugins__Pools__EgressProxy__ListenAddress
            value: "127.0.0.1"
          - name: Plugins__Pools__EgressProxy__Port
            value: {{ include "reeve.pools.egressPort" . | quote }}
          - name: Plugins__Pools__EgressProxy__AdvertisedHost
            value: "127.0.0.1"
          {{- end }}
          {{- include "reeve.cluster.env" . | trim | nindent 10 }}
          {{- /* Start-up fails without a replica id, clustered or not, so the pod name is always exported. */}}
          - name: REPLICA_ID
            valueFrom:
              fieldRef:
                fieldPath: metadata.name
          {{- /* The replica count a plugin update waits for: the operator's value, else replicaCount. */}}
          {{- $fleetSize := .Values.workloads.pluginRoll.fleetSize }}
          {{- if not $clustered }}
            {{- $fleetSize = 1 }}
          {{- else if or (kindIs "invalid" $fleetSize) (eq (toString $fleetSize) "") }}
            {{- $fleetSize = .Values.replicaCount }}
          {{- end }}
          - name: Workloads__PluginRoll__FleetSize
            value: {{ $fleetSize | quote }}
          - name: Analytics__RawRetentionDays
            value: {{ .Values.analytics.rawRetentionDays | quote }}
          - name: Analytics__HourlyRetentionDays
            value: {{ .Values.analytics.hourlyRetentionDays | quote }}
          - name: Analytics__RoutingThresholdDays
            value: {{ .Values.analytics.routingThresholdDays | quote }}
          - name: CameraMotion__PtzQuietSeconds
            value: {{ .Values.cameraMotion.ptzQuietSeconds | quote }}
          {{- $park := .Values.automations.durableSleep.parkWhenAtLeastSeconds }}
          - name: Workflow__Engine__DurableSleepParkWhenAtLeastSeconds
            {{- if or (kindIs "invalid" $park) (eq (toString $park) "") }}
            value: ""
            {{- else }}
            value: {{ include "reeve.wholeNumber" (dict "key" "automations.durableSleep.parkWhenAtLeastSeconds" "value" $park "min" 1 "max" 86400) | quote }}
            {{- end }}
          {{- /* The only freshness threshold the chart exports: a phone's reporting cadence is set by the
                 handset's power manager, not by anything the deployment can see, so it is the one window an
                 operator has to be able to widen. */}}
          - name: Automations__Freshness__PresenceLabelTtlSeconds
            value: {{ .Values.automations.freshness.presenceLabelTtlSeconds | quote }}
          - name: Database__Pool__MaxSize
            value: {{ .Values.database.pool.maxSize | quote }}
          {{- /* A second pool beside the one above: storage calls hold this connection for the length of a
                 transfer, so it is sized and budgeted separately against the server's connection limit. */}}
          - name: Database__ObjectStoragePool__MaxSize
            value: {{ .Values.database.objectStoragePool.maxSize | quote }}
          {{- /* Its pair is the pod's terminationGracePeriodSeconds; the chart refuses a pair with no room. */}}
          - name: Hosting__ShutdownTimeoutSeconds
            value: {{ include "reeve.backend.shutdownTimeoutSeconds" . | quote }}
          {{- /* Deployment-capability flag surfaced to the SPA, sourced from the SAME value that gates
                 the matter-bridge Deployment so the menu item follows the sidecar. */}}
          - name: Features__MatterBridge
            value: {{ .Values.adapters.matterBridge.enabled | default false | quote }}
          {{- if .Values.cameras.mediaPlane.enabled }}
          {{- /* Both of the plane's APIs are ClusterIP-only and named here rather than by an operator:
                 whoever can write a path can point a camera at an address of their choosing. */}}
          - name: Cameras__MediaPlane__Enabled
            value: "true"
          - name: Cameras__MediaPlane__ControlAddress
            value: "http://{{ include "reeve.fullname" . }}-media-plane-control:{{ .Values.cameras.mediaPlane.controlPort }}/"
          {{- /* The -control Service, not the published one: signalling and the control API are both on
                 it, and the media Service carries the muxed media port and nothing else. */}}
          - name: Cameras__MediaPlane__SignallingAddress
            value: "http://{{ include "reeve.fullname" . }}-media-plane-control:{{ .Values.cameras.mediaPlane.signallingPort }}/"
          - name: Cameras__MediaPlane__Username
            value: {{ .Values.cameras.mediaPlane.auth.username | quote }}
          - name: Cameras__MediaPlane__Password_FILE
            value: {{ include "reeve.mediaPlane.passwordFile" . | quote }}
          {{- /* The server's own readTimeout, mirrored: the backend's WHEP wait sits one step above it
                 and its ingest budget one step below, and two numbers for one ladder is how they
                 drift. Raising the value below raises all three together. */}}
          - name: Cameras__MediaPlane__PlaneReadTimeout
            value: {{ include "reeve.mediaPlane.readTimeout" . | quote }}
          {{- range $i, $url := include "reeve.mediaPlane.viewerStunUrls" . | fromJsonArray }}
          - name: Cameras__MediaPlane__ViewerStunUrls__{{ $i }}
            value: {{ $url | quote }}
          {{- end }}
          {{- if .Values.cameras.mediaPlane.remux.enabled }}
          {{- /* The remux turns a plane path into progressive fMP4 and a JPEG still — the transports a
                 camera that publishes only into the plane has never had. Its API takes no credential
                 (the image ignores the fields), so it is ClusterIP-only and the backend is its one
                 caller; a NetworkPolicy is what narrows that further. */}}
          - name: Cameras__MediaPlane__RemuxAddress
            value: "http://{{ include "reeve.fullname" . }}-media-plane-control:{{ .Values.cameras.mediaPlane.remux.apiPort }}/"
          {{- /* Resolved in the REMUX's namespace, not this one: it shares the plane's, so loopback is
                 the address, and the credential on it never crosses a network at all. */}}
          - name: Cameras__MediaPlane__RtspAddress
            value: "rtsp://127.0.0.1:{{ .Values.cameras.mediaPlane.rtspPort }}/"
          {{- if .Values.cameras.mediaPlane.remux.gpu.enabled }}
          {{- /* Only where a card is bound: go2rtc refuses a source asking for a device its own config
                 names no entry for, so this mirrors the seed rather than stating a preference. */}}
          - name: Cameras__MediaPlane__EncoderHardware
            value: {{ .Values.cameras.mediaPlane.remux.gpu.encoder | quote }}
          {{- end }}
          {{- end }}
          {{- if .Values.cameras.mediaPlane.ingest.enabled }}
          {{- /* THIS replica's address and not the Service's: the negotiation lives on the pod that
                 answered, and the plane ends it at the address that answer handed back. */}}
          - name: Cameras__MediaPlane__IngestAddress
            value: "http://$(REEVE_POD_IP):8080/"
          - name: Cameras__MediaPlane__IngestSecret_FILE
            value: {{ include "reeve.mediaPlane.ingestFile" . | quote }}
          {{- end }}
          {{- end }}
          {{- /* Rendered even when off, so a "false" in the pod spec says it was turned off on purpose. */}}
          - name: ForwardedHeaders__Enabled
            value: {{ .Values.forwardedHeaders.enabled | quote }}
          {{- if .Values.forwardedHeaders.enabled }}
          {{- with .Values.forwardedHeaders.trustedNetworks }}
          - name: ForwardedHeaders__TrustedNetworks
            value: {{ if kindIs "string" . }}{{ . | quote }}{{ else }}{{ join "," . | quote }}{{ end }}
          {{- end }}
          - name: ForwardedHeaders__ForwardLimit
            value: {{ include "reeve.wholeNumber" (dict "key" "forwardedHeaders.forwardLimit" "value" .Values.forwardedHeaders.forwardLimit "min" 1) | quote }}
          {{- $forwardedFor := .Values.forwardedHeaders.forwardedForHeader | default "" | toString }}
          {{- if not (regexMatch "^[A-Za-z0-9-]+$" $forwardedFor) }}
          {{- fail (printf "forwardedHeaders.forwardedForHeader must be a header name such as X-Forwarded-For or CF-Connecting-IP, got %q" $forwardedFor) }}
          {{- end }}
          {{- if eq (lower $forwardedFor) "x-original-for" }}
          {{- fail "forwardedHeaders.forwardedForHeader must not be X-Original-For: the middleware strips it from every request before it is read" }}
          {{- end }}
          - name: ForwardedHeaders__ForwardedForHeaderName
            value: {{ $forwardedFor | quote }}
          {{- end }}
          {{- /* Reeve defaults to "reeve-backend"; any other release name would hand adapter
                 pods a hostname that does not resolve. The namespace it reads from the pod itself. */}}
          - name: Workloads__GatewayEndpoint__BackendServiceName
            value: {{ include "reeve.backend.serviceName" . | quote }}
          {{- with .Values.workloads.defaultStorageClassName }}
          {{- /* A seed, not a setting: the backend writes it into an empty workload settings row at start. */}}
          - name: Workloads__DefaultStorageClassName
            value: {{ . | quote }}
          {{- end }}
          {{- $ca := .Values.tls.trustedCaCertificates | default "" }}
          {{- $caFrom := .Values.tls.trustedCaCertificatesFrom | default dict }}
          {{- if and $ca (or $caFrom.configMap $caFrom.key) }}{{- fail "set either tls.trustedCaCertificates or tls.trustedCaCertificatesFrom, not both" }}{{- end }}
          {{- if and $caFrom.key (not $caFrom.configMap) }}{{- fail "tls.trustedCaCertificatesFrom.configMap is required when key is set" }}{{- end }}
          {{- if $caFrom.configMap }}
          - name: Tls__TrustedCaCertificates
            valueFrom:
              configMapKeyRef:
                name: {{ $caFrom.configMap | quote }}
                key: {{ required "tls.trustedCaCertificatesFrom.key is required with configMap" $caFrom.key | quote }}
          {{- else if $ca }}
          - name: Tls__TrustedCaCertificates
            value: {{ $ca | quote }}
          {{- end }}
          {{- /* The image runs as an uid with HOME=/ and the root filesystem is read-only, so the Extism/wasmtime
                 compile cache (under XDG_CACHE_HOME, else $HOME/.cache) has no writable home and every WASM
                 plugin fails to compile with "Read-only file system". Point it at the writable /tmp emptyDir. */}}
          - name: XDG_CACHE_HOME
            value: /tmp/.cache
          {{- /* Before extraEnv on purpose: the last duplicate name wins, so extraEnv can still set any
                 WorkloadObservationReplicationOptions key the chart does not surface. */}}
          {{- include "reeve.observationReplication.env" . | nindent 10 }}
          {{- with .Values.backend.extraEnv }}
          {{- toYaml . | nindent 10 }}
          {{- end }}
          {{- if .Values.persistence.plugins.enabled }}
          {{- /* Installed (custom) plugins are written to and loaded from this PVC-backed dir. Built-ins
                 stay at /app/plugins from the image — this is an ADDITIONAL load root. */}}
          - name: Plugins__CustomPluginsDirectory
            value: {{ .Values.persistence.plugins.mountPath | quote }}
          {{- end }}
          {{- /* No Workloads__Kubernetes__* env is emitted, and that is not an omission. Every one of those
                 settings - namespace, defaultStorageClassName, imagePullSecretName - lives in the
                 DB-backed `workload-orchestrator` settings row that the operator edits under Integrations, and
                 KubernetesProviderSettings is deserialised from that document alone. It is never bound from
                 IConfiguration, so the chart emitted five variables nothing has ever read; FullnamePrefix was
                 not even a field on any settings type. The two keys the backend really does read from
                 configuration are the AllowKubeconfig/KubeconfigPath dev seam, and those stay unemitted on
                 purpose - they are dev/e2e only. The one exception is workloads.defaultStorageClassName above,
                 emitted as Workloads__DefaultStorageClassName: it only seeds an empty row at start. */}}
        {{- with .Values.resources.backend }}
        resources:
          {{- toYaml . | nindent 10 }}
        {{- end }}
        volumeMounts:
          - name: tmp
            mountPath: /tmp
          - name: kube-api-access
            mountPath: /var/run/secrets/kubernetes.io/serviceaccount
            readOnly: true
          {{- if $defaultPoolSidecar }}
          - name: default-pool-token
            mountPath: {{ include "reeve.defaultPool.backendTokenDirectory" . }}
            readOnly: true
          {{- end }}
          {{- if and .Values.adapters.matterBridge.enabled (include "reeve.matterBridge.tokenMountNeeded" .) }}
          - name: matter-bridge-token
            mountPath: /run/reeve-secrets/matter-bridge
            readOnly: true
          {{- end }}
          {{- if and (eq (include "reeve.prometheusScrapeEnabled" .) "true") (include "reeve.metrics.bearerTokenMountNeeded" .) }}
          - name: metrics-token
            mountPath: /run/reeve-secrets/metrics
            readOnly: true
          {{- end }}
          {{- if and .Values.cameras.mediaPlane.enabled (include "reeve.mediaPlane.passwordMountNeeded" .) }}
          - name: media-plane-password
            mountPath: /run/reeve-secrets/media-plane
            readOnly: true
          {{- end }}
          {{- if and .Values.cameras.mediaPlane.enabled .Values.cameras.mediaPlane.ingest.enabled (include "reeve.mediaPlane.ingestMountNeeded" .) }}
          - name: media-plane-ingest
            mountPath: /run/reeve-secrets/media-plane-ingest
            readOnly: true
          {{- end }}
          {{- if include "reeve.redis.passwordMountNeeded" . }}
          - name: redis-password
            mountPath: /run/reeve-secrets/redis
            readOnly: true
          {{- end }}
          {{- include "reeve.backend.hostSecretMounts" (dict "root" . "serving" true) | trim | nindent 10 }}
          {{- if include "reeve.managed.mountNeeded" . }}
          - name: managed-config
            mountPath: {{ include "reeve.managed.directory" . }}
            readOnly: true
          {{- end }}
          {{- with .Values.backend.extraVolumeMounts }}{{ toYaml . | nindent 10 }}{{- end }}
          {{- if .Values.persistence.plugins.enabled }}
          - name: plugins
            mountPath: {{ .Values.persistence.plugins.mountPath }}
          {{- end }}
    volumes:
      - name: tmp
        emptyDir: {}
      {{- /* What the platform's automount provides, for the backend container alone. */}}
      - name: kube-api-access
        projected:
          sources:
            - serviceAccountToken:
                path: token
            - configMap:
                name: kube-root-ca.crt
                items:
                  - key: ca.crt
                    path: ca.crt
            - downwardAPI:
                items:
                  - path: namespace
                    fieldRef:
                      fieldPath: metadata.namespace
      {{- if $defaultPoolSidecar }}
      {{- include "reeve.defaultPool.volumes" . | nindent 6 }}
      {{- end }}
      {{- include "reeve.backend.hostSecretVolumes" (dict "root" . "serving" true) | trim | nindent 6 }}
      {{- if include "reeve.managed.mountNeeded" . }}
      - name: managed-config
        configMap:
          name: {{ include "reeve.managed.configMapName" . }}
      {{- end }}
      {{- if include "reeve.redis.passwordMountNeeded" . }}
      - name: redis-password
        secret:
          secretName: {{ include "reeve.redis.passwordSecretName" . }}
          items:
            - key: {{ include "reeve.redis.passwordSecretKey" . }}
              path: password
      {{- end }}
      {{- if and .Values.adapters.matterBridge.enabled (include "reeve.matterBridge.tokenMountNeeded" .) }}
      - name: matter-bridge-token
        secret:
          secretName: {{ include "reeve.matterBridge.tokenSecretName" . }}
          items:
            - key: {{ include "reeve.matterBridge.tokenSecretKey" . }}
              path: token
      {{- end }}
      {{- if and (eq (include "reeve.prometheusScrapeEnabled" .) "true") (include "reeve.metrics.bearerTokenMountNeeded" .) }}
      - name: metrics-token
        secret:
          secretName: {{ include "reeve.metrics.bearerTokenSecretName" . }}
          items:
            - key: {{ include "reeve.metrics.bearerTokenSecretKey" . }}
              path: bearer-token
      {{- end }}
      {{- if .Values.cameras.mediaPlane.enabled }}
      {{- $mediaPasswordRef := include "reeve.mediaPlane.passwordRef" . | fromYaml }}
      {{- if include "reeve.mediaPlane.passwordMountNeeded" . }}
      - name: media-plane-password
        secret:
          secretName: {{ $mediaPasswordRef.name }}
          items:
            - key: {{ $mediaPasswordRef.key }}
              path: password
      {{- end }}
      {{- if .Values.cameras.mediaPlane.ingest.enabled }}
      {{- if include "reeve.mediaPlane.ingestMountNeeded" . }}
      {{- $mediaIngestRef := include "reeve.mediaPlane.ingestSecretRef" . | fromYaml }}
      - name: media-plane-ingest
        secret:
          secretName: {{ $mediaIngestRef.name }}
          items:
            - key: {{ $mediaIngestRef.key }}
              path: ingest-secret
      {{- end }}
      {{- end }}
      {{- end }}
      {{- with .Values.backend.extraVolumes }}{{ toYaml . | nindent 6 }}{{- end }}
      {{- if .Values.persistence.plugins.enabled }}
      {{- if eq $mode "ephemeral" }}
      - name: plugins
        # Per-replica scratch root: each pod gets its own empty dir and the backend re-pulls the
        # installed custom-plugin set into it on boot.
        emptyDir: {}
      {{- end }}
      {{- /* perReplica mode: the plugins volume is provided per-pod by the StatefulSet's
             volumeClaimTemplates, so it is intentionally OMITTED from the pod spec here. */}}
      {{- end }}
    {{- with .Values.nodeSelector }}
    nodeSelector:
      {{- toYaml . | nindent 6 }}
    {{- end }}
    {{- with .Values.affinity }}
    affinity:
      {{- toYaml . | nindent 6 }}
    {{- end }}
    {{- with .Values.tolerations }}
    tolerations:
      {{- toYaml . | nindent 6 }}
    {{- end }}
{{- end }}

{{- define "reeve.secrets.validateSources" -}}
{{- $providerIds := dict -}}
{{- range $i, $provider := .Values.secretProviders -}}
{{- if not $provider.id -}}{{- fail (printf "secretProviders[%d].id is required." $i) -}}{{- end -}}
{{- if not (regexMatch "^[a-z0-9]+(-[a-z0-9]+)*$" $provider.id) -}}{{- fail (printf "secretProviders[%d].id must contain lowercase letters, digits, and hyphens." $i) -}}{{- end -}}
{{- if hasKey $providerIds $provider.id -}}{{- fail (printf "secretProviders[%d].id duplicates %q." $i $provider.id) -}}{{- end -}}
{{- $_ := set $providerIds $provider.id true -}}
{{- if ne $provider.type "vault" -}}{{- fail (printf "secretProviders[%d].type must be vault." $i) -}}{{- end -}}
{{- $p := $provider.parameters | default dict -}}
{{- if not $p.address -}}{{- fail (printf "secretProviders[%d].parameters.address is required." $i) -}}{{- end -}}
{{- if not $p.kvMount -}}{{- fail (printf "secretProviders[%d].parameters.kvMount is required." $i) -}}{{- end -}}
{{- $auth := $p.auth | default dict -}}
{{- $method := $auth.method | default "" -}}
{{- if not (has $method (list "kubernetes" "approle" "token")) -}}{{- fail (printf "secretProviders[%d].parameters.auth.method must be kubernetes, approle, or token." $i) -}}{{- end -}}
{{- if eq $method "kubernetes" -}}{{- $k := $auth.kubernetes | default dict -}}{{- if or (not $k.role) (not $k.audience) -}}{{- fail (printf "secretProviders[%d] kubernetes auth requires role and audience." $i) -}}{{- end -}}{{- end -}}
{{- if and (eq $method "kubernetes") $auth.kubernetes.expirationSeconds (lt (int $auth.kubernetes.expirationSeconds) 600) -}}{{- fail (printf "secretProviders[%d] kubernetes.expirationSeconds must be at least 600." $i) -}}{{- end -}}
{{- if eq $method "approle" -}}{{- $a := $auth.approle | default dict -}}{{- range $key := list "roleId" "secretId" -}}{{- $source := get $a $key | default dict -}}{{- if or (not $source.existingSecret) (not $source.existingSecret.name) (not $source.existingSecret.key) -}}{{- fail (printf "secretProviders[%d] approle.%s requires existingSecret.name and existingSecret.key." $i $key) -}}{{- end -}}{{- end -}}{{- end -}}
{{- if eq $method "token" -}}{{- $t := $auth.token | default dict -}}{{- if or (not $t.existingSecret) (not $t.existingSecret.name) (not $t.existingSecret.key) -}}{{- fail (printf "secretProviders[%d] token auth requires existingSecret.name and existingSecret.key." $i) -}}{{- end -}}{{- end -}}
{{- with $p.caBundle }}{{- if or (not (or .configMap .secret)) (not .key) }}{{- fail (printf "secretProviders[%d].parameters.caBundle requires configMap or secret and key." $i) }}{{- end }}{{- if and .configMap .secret }}{{- fail (printf "secretProviders[%d].parameters.caBundle accepts only one of configMap or secret." $i) }}{{- end }}{{- end }}
{{- end -}}
{{- range $i, $rule := .Values.networkPolicy.egressSecretProviders -}}
{{- if not $rule.cidr -}}{{- fail (printf "networkPolicy.egressSecretProviders[%d].cidr is required." $i) -}}{{- end -}}
{{- if and $rule.port (or (lt (int $rule.port) 1) (gt (int $rule.port) 65535)) -}}{{- fail (printf "networkPolicy.egressSecretProviders[%d].port must be between 1 and 65535." $i) -}}{{- end -}}
{{- end -}}
{{- $secretTimeout := int .Values.backend.secretReferenceTimeoutSeconds -}}
{{- $startupBudget := add (int .Values.startupProbe.initialDelaySeconds) (mul (int .Values.startupProbe.periodSeconds) (int .Values.startupProbe.failureThreshold)) -}}
{{- $secretRefConfigured := false -}}
{{- $secretEnv := include "reeve.backend.startupSecretEnv" (dict "root" $ "serving" true) | fromYamlArray -}}
{{- range $entry := $secretEnv -}}
{{- if hasSuffix "_ref" (lower $entry.name) -}}{{- $secretRefConfigured = true -}}{{- end -}}
{{- end -}}
{{- range $i, $extra := .Values.backend.extraEnv -}}
{{- $extraName := toString (default "" $extra.name) -}}
{{- if and (gt (len $.Values.secretProviders) 0) (hasPrefix "SecretProviders__" $extraName) -}}{{- fail (printf "backend.extraEnv[%d] cannot override SecretProviders__; configure the entry through secretProviders." $i) -}}{{- end -}}
{{- if hasSuffix "_ref" (lower $extraName) -}}{{- $secretRefConfigured = true -}}{{- end -}}
{{- if eq $extraName "REEVE_SECRET_REF_TIMEOUT_SECONDS" -}}{{- fail "backend.extraEnv cannot override REEVE_SECRET_REF_TIMEOUT_SECONDS; use backend.secretReferenceTimeoutSeconds." -}}{{- end -}}
{{- if eq $extraName "Database__StartupWaitSeconds" -}}{{- fail "backend.extraEnv cannot override Database__StartupWaitSeconds; use backend.postgresStartupWaitSeconds." -}}{{- end -}}
{{- end -}}
{{- $postgresWait := int .Values.backend.postgresStartupWaitSeconds -}}
{{- if or (lt $postgresWait 0) (gt $postgresWait 600) -}}{{- fail "backend.postgresStartupWaitSeconds must be between 0 and 600." -}}{{- end -}}
{{- if and $secretRefConfigured (not .Values.startupProbe.enabled) -}}{{- fail "startupProbe.enabled must remain true when startup secret refs are configured; the secret wait would outlast the liveness probe." -}}{{- end -}}
{{- if and $secretRefConfigured .Values.startupProbe.enabled (or (lt $secretTimeout 1) (gt (add $secretTimeout $postgresWait 60) $startupBudget)) -}}{{- fail "backend.secretReferenceTimeoutSeconds plus backend.postgresStartupWaitSeconds must be positive and leave at least 60 seconds inside the enabled startup probe budget." -}}{{- end -}}
{{- if and .Values.startupProbe.enabled (gt (add $postgresWait 20) $startupBudget) -}}{{- fail "backend.postgresStartupWaitSeconds plus 20 seconds (one connect timeout and retry) must fit inside the enabled startup probe budget." -}}{{- end -}}
{{- $redisPasswordSource := include "reeve.redis.passwordSource" . | fromYaml -}}
{{- $metricsTokenSource := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{- $matterTokenSource := include "reeve.matterBridge.tokenSource" . | fromYaml -}}
{{- $matterDacKeySource := include "reeve.matterBridge.dacKeySource" . | fromYaml -}}
{{- $mediaPasswordSource := include "reeve.mediaPlane.passwordSource" . | fromYaml -}}
{{- $mediaIngestSource := include "reeve.mediaPlane.ingestSource" . | fromYaml -}}
{{- $redisPasswordName := ternary "redis.builtin.passwordSource" "redis.external.password" (and .Values.redis.builtin.enabled true) -}}
{{- $askKeySource := include "reeve.clusterAsk.keySource" . | fromYaml -}}
{{- $askPreviousKeySource := .Values.cluster.ask.previousKeySource | default dict -}}
{{- if and (or $askPreviousKeySource.value $askPreviousKeySource.existingSecret $askPreviousKeySource.externalSecret $askPreviousKeySource.file $askPreviousKeySource.ref) (not (include "reeve.secret.mode" (dict "root" . "id" "cluster-ask-key"))) -}}{{- fail "cluster.ask.previousKeySource only verifies during a rotation and needs a key: remove cluster.ask.allowNoKey." -}}{{- end -}}
{{- if and .Values.cluster.ask.acceptUnauthenticated (not (include "reeve.secret.mode" (dict "root" . "id" "cluster-ask-key"))) -}}{{- fail "cluster.ask.acceptUnauthenticated only applies while introducing the Ask key: remove cluster.ask.allowNoKey, or the flag." -}}{{- end -}}
{{- $sources := dict "secrets.jwtSigningKey" .Values.secrets.jwtSigningKey "secrets.bootstrapAdminPassword" .Values.secrets.bootstrapAdminPassword "secrets.oidcStateSigningKey" .Values.secrets.oidcStateSigningKey "dataProtection.kek" .Values.dataProtection.kek "database.password" .Values.database.password $redisPasswordName $redisPasswordSource "metrics.bearerToken" $metricsTokenSource "adapters.matterBridge.workloadToken" $matterTokenSource "adapters.matterBridge.dacKey" $matterDacKeySource "cameras.mediaPlane.auth.password" $mediaPasswordSource "cameras.mediaPlane.ingest.secret" $mediaIngestSource "cluster.ask.keySource" $askKeySource "cluster.ask.previousKeySource" $askPreviousKeySource -}}
{{- if eq (include "reeve.defaultPool.mode" .) "sidecar" -}}
{{- $_ := set $sources "defaultPool.tokenSource" (include "reeve.defaultPool.tokenSource" . | fromYaml) -}}
{{- end -}}
{{- range $name, $source := $sources }}
{{- if and $source.ref (not (has $name (list "database.password" "secrets.jwtSigningKey" "secrets.bootstrapAdminPassword" "secrets.oidcStateSigningKey" "dataProtection.kek" "cluster.ask.keySource" "cluster.ask.previousKeySource"))) -}}{{- fail (printf "%s does not support a ref source; use value, existingSecret, externalSecret, or file." $name) -}}{{- end -}}
{{- $count := 0 -}}
{{- $set := list -}}
{{- range $key := list "value" "existingSecret" "externalSecret" "file" "ref" -}}
{{- $value := get $source $key -}}
{{- if and $value (ne (toString $value) "") (ne (toString $value) "<nil>") -}}{{- $count = add1 $count -}}{{- $set = append $set (printf "%s.%s" $name $key) -}}{{- end -}}
{{- end -}}
{{- if and (eq $name "database.password") (or (and $.Values.postgresql.external.existingSecret (not $.Values.postgresql.external.useCnpgSecret))) }}{{- $count = add1 $count -}}{{- $set = append $set "postgresql.* password source" -}}{{- end -}}
{{- $choices := ternary "value, existingSecret or externalSecret" "value, existingSecret, externalSecret, file, or ref" (eq $name "redis.builtin.passwordSource") -}}
{{- if gt $count 1 -}}{{- fail (printf "%s has multiple secret sources set: %s. Choose exactly one of %s." $name (join ", " $set) $choices) -}}{{- end -}}
{{- if eq $name "redis.external.password" -}}
{{- $canonical := $.Values.redis.external.passwordSource | default dict -}}
{{- if and (or $canonical.value $canonical.existingSecret $canonical.externalSecret $canonical.file) (or $.Values.redis.external.password $.Values.redis.external.existingSecret) -}}{{- fail "redis.external.passwordSource cannot be combined with redis.external.password or redis.external.existingSecret." -}}{{- end -}}
{{- end -}}
{{- if eq $name "metrics.bearerToken" -}}
{{- $canonical := $.Values.metrics.bearerTokenSource | default dict -}}
{{- if and (or $canonical.value $canonical.existingSecret $canonical.externalSecret $canonical.file) $.Values.metrics.bearerToken -}}{{- fail "metrics.bearerTokenSource cannot be combined with metrics.bearerToken." -}}{{- end -}}
{{- end -}}
{{- if eq $name "adapters.matterBridge.workloadToken" -}}
{{- $canonical := $.Values.adapters.matterBridge.workloadTokenSource | default dict -}}
{{- if and (or $canonical.value $canonical.existingSecret $canonical.externalSecret $canonical.file) $.Values.adapters.matterBridge.workloadTokenSecret -}}{{- fail "adapters.matterBridge.workloadTokenSource cannot be combined with adapters.matterBridge.workloadTokenSecret." -}}{{- end -}}
{{- end -}}
{{- if eq $name "cameras.mediaPlane.auth.password" -}}
{{- $canonical := $.Values.cameras.mediaPlane.auth.passwordSource | default dict -}}
{{- if and (or $canonical.value $canonical.existingSecret $canonical.externalSecret $canonical.file) (or $.Values.cameras.mediaPlane.auth.password $.Values.cameras.mediaPlane.auth.existingSecret) -}}{{- fail "cameras.mediaPlane.auth.passwordSource cannot be combined with cameras.mediaPlane.auth.password or existingSecret." -}}{{- end -}}
{{- end -}}
{{- if eq $name "cameras.mediaPlane.ingest.secret" -}}
{{- $canonical := $.Values.cameras.mediaPlane.ingest.secretSource | default dict -}}
{{- if and (or $canonical.value $canonical.existingSecret $canonical.externalSecret $canonical.file) (or $.Values.cameras.mediaPlane.ingest.secret $.Values.cameras.mediaPlane.ingest.existingSecret) -}}{{- fail "cameras.mediaPlane.ingest.secretSource cannot be combined with cameras.mediaPlane.ingest.secret or existingSecret." -}}{{- end -}}
{{- end -}}
{{- if $source.externalSecret -}}
{{- $remote := $source.externalSecret.remoteRef | default dict -}}
{{- $store := $source.externalSecret.storeRef | default dict -}}
{{- if not $remote.key -}}{{- fail (printf "%s.externalSecret.remoteRef.key is required." $name) -}}{{- end -}}
{{- if not $store.name -}}{{- fail (printf "%s.externalSecret.storeRef.name is required." $name) -}}{{- end -}}
{{- end -}}
{{- if and $source.existingSecret (not (kindIs "string" $source.existingSecret)) (not $source.existingSecret.name) -}}{{- fail (printf "%s.existingSecret.name is required when the object form is used." $name) -}}{{- end -}}
{{- end -}}
{{- end -}}

{{/*
Which object provides a setting's Secret. The single decision behind secret.yaml (renders the Secret for
"value") and external-secret.yaml (renders the ExternalSecret for "externalSecret"), so the
two can neither both step aside nor both render. "" means no explicit source, where the chart may still generate one.
Call with (dict "root" $ "id" "<setting id>"); prints one of ref, file, existingSecret, externalSecret, value.
*/}}
{{- define "reeve.secret.mode" -}}
{{- $r := .root -}}
{{- $s := dict -}}
{{- if eq .id "jwt" }}{{ $s = $r.Values.secrets.jwtSigningKey }}
{{- else if eq .id "bootstrap" }}{{ $s = $r.Values.secrets.bootstrapAdminPassword }}
{{- else if eq .id "oidc-state" }}{{ $s = $r.Values.secrets.oidcStateSigningKey }}
{{- else if eq .id "dataprotection-kek" }}{{ $s = $r.Values.dataProtection.kek }}
{{- else if eq .id "dataprotection-kek-previous" }}{{ $s = $r.Values.dataProtection.kekPrevious }}
{{- else if eq .id "database-password" }}{{ $s = $r.Values.database.password }}
{{- else if eq .id "redis-password" }}{{ $s = include "reeve.redis.passwordSource" $r | fromYaml }}
{{- else if eq .id "metrics-token" }}{{ $s = include "reeve.metrics.bearerTokenSource" $r | fromYaml }}
{{- else if eq .id "matter-token" }}{{ $s = include "reeve.matterBridge.tokenSource" $r | fromYaml }}
{{- else if eq .id "matter-dac-key" }}{{ $s = include "reeve.matterBridge.dacKeySource" $r | fromYaml }}
{{- else if eq .id "media-password" }}{{ $s = include "reeve.mediaPlane.passwordSource" $r | fromYaml }}
{{- else if eq .id "media-ingest" }}{{ $s = include "reeve.mediaPlane.ingestSource" $r | fromYaml }}
{{- else if eq .id "cluster-ask-key" }}{{ $s = include "reeve.clusterAsk.keySource" $r | fromYaml }}
{{- else if eq .id "cluster-ask-previous-key" }}{{ $s = $r.Values.cluster.ask.previousKeySource | default dict }}
{{- else if eq .id "default-pool-token" }}{{ $s = include "reeve.defaultPool.tokenSource" $r | fromYaml }}
{{- else }}{{ fail (printf "reeve.secret.mode: unknown secret id %q" .id) }}
{{- end -}}
{{- if $s.ref }}{{- if has .id (list "jwt" "bootstrap" "oidc-state" "database-password" "dataprotection-kek" "dataprotection-kek-previous" "cluster-ask-key" "cluster-ask-previous-key") }}ref{{- else }}{{- fail (printf "secret id %q does not support a provider ref." .id) }}{{- end }}
{{- else if $s.file }}file
{{- else if $s.existingSecret }}existingSecret
{{- else if $s.externalSecret }}externalSecret
{{- else if $s.value }}value
{{- end -}}
{{- end -}}

{{- define "reeve.secret.name" -}}
{{- $source := .source -}}
{{- if $source.externalSecret }}{{ default .fallback $source.externalSecret.targetName }}
{{- else if $source.existingSecret }}{{- if kindIs "string" $source.existingSecret }}{{ $source.existingSecret }}{{ else }}{{ $source.existingSecret.name }}{{ end }}
{{- else if .existingName }}{{ .existingName }}
{{- else }}{{ .fallback }}{{ end -}}
{{- end -}}

{{- define "reeve.secret.key" -}}
{{- $s := .source -}}
{{- if $s.externalSecret }}{{ default .fallback $s.externalSecret.targetKey }}
{{- else if $s.existingSecret }}{{- if kindIs "string" $s.existingSecret }}{{ default .fallback $s.existingSecretKey }}{{ else }}{{ default .fallback $s.existingSecret.key }}{{ end }}
{{- else }}{{ .fallback }}{{ end -}}
{{- end -}}

{{- define "reeve.database.passwordSecretName" -}}
{{- $s := .Values.database.password -}}
{{- if or $s.externalSecret $s.existingSecret $s.value }}{{ include "reeve.secret.name" (dict "root" . "source" $s "fallback" (printf "%s-postgresql-secret" (include "reeve.fullname" .)) "existingName" "") }}
{{- else if .Values.postgresql.external.existingSecret }}{{ .Values.postgresql.external.existingSecret }}
{{- else }}{{ include "reeve.fullname" . }}-postgresql-secret{{ end -}}
{{- end -}}

{{- define "reeve.database.passwordSecretKey" -}}
{{- $s := .Values.database.password -}}
{{- if or $s.externalSecret $s.existingSecret $s.value }}{{ include "reeve.secret.key" (dict "source" $s "fallback" "password") }}
{{- else if .Values.postgresql.external.existingSecret }}{{ .Values.postgresql.external.existingSecretPasswordKey }}
{{- else }}password{{ end -}}
{{- end -}}

{{- define "reeve.backend.migrationDatabaseSecretName" -}}
{{- $r := .root -}}
{{- $mode := include "reeve.secret.mode" (dict "root" $r "id" "database-password") -}}
{{- $generated := eq $mode "value" -}}
{{- if or $generated (eq $mode "externalSecret") }}{{- printf "%s-db-migrate-database" (include "reeve.fullname" $r) }}{{- else }}{{- include "reeve.database.passwordSecretName" $r }}{{- end -}}
{{- end -}}

{{- define "reeve.backend.migrationBootstrapSecretName" -}}
{{- $r := .root -}}
{{- $mode := include "reeve.secret.mode" (dict "root" $r "id" "bootstrap") -}}
{{- if or (eq $mode "value") (eq $mode "externalSecret") }}{{- printf "%s-db-migrate-bootstrap" (include "reeve.fullname" $r) }}{{- else }}{{- include "reeve.secret.name" (dict "root" $r "source" $r.Values.secrets.bootstrapAdminPassword "fallback" (printf "%s-bootstrap" (include "reeve.fullname" $r)) "existingName" $r.Values.secrets.bootstrapAdminPassword.existingSecret) }}{{- end -}}
{{- end -}}

{{/*
Whether any source supplies the database password. Env, mount and volume all key off this one answer.
*/}}
{{- define "reeve.database.passwordConfigured" -}}
{{- if or .Values.database.password.ref .Values.database.password.file .Values.database.password.value .Values.database.password.existingSecret .Values.database.password.externalSecret .Values.postgresql.external.existingSecret }}true{{ end -}}
{{- end -}}

{{/*
Host secrets, called with (dict "root" $ "serving" <bool>). Migration needs database/bootstrap secrets and
Data Protection KEKs; JWT and OIDC secrets remain serving-only.
*/}}
{{- define "reeve.backend.hostSecretEnv" -}}
{{- $r := .root -}}
{{ include "reeve.backend.secretProviderEnv" $r }}
{{ include "reeve.backend.startupSecretEnv" . }}
{{- end -}}

{{- define "reeve.backend.startupSecretEnv" -}}
{{- $r := .root -}}
- name: REEVE_SECRET_REF_TIMEOUT_SECONDS
  value: {{ $r.Values.backend.secretReferenceTimeoutSeconds | quote }}
- name: Database__StartupWaitSeconds
  value: {{ $r.Values.backend.postgresStartupWaitSeconds | quote }}
{{- if $r.Values.database.password.ref }}
- name: Database__Password_REF
  value: {{ $r.Values.database.password.ref | quote }}
{{- else if include "reeve.database.passwordConfigured" $r }}
- name: Database__Password_FILE
  value: {{ if $r.Values.database.password.file }}{{ $r.Values.database.password.file | quote }}{{ else }}"/run/reeve-secrets/database-password/password"{{ end }}
{{- end }}
{{- if .serving }}
{{- if $r.Values.secrets.jwtSigningKey.ref }}
- name: Authentication__Jwt__SigningKey_REF
  value: {{ $r.Values.secrets.jwtSigningKey.ref | quote }}
{{- else }}
- name: Authentication__Jwt__SigningKey_FILE
  value: {{ if $r.Values.secrets.jwtSigningKey.file }}{{ $r.Values.secrets.jwtSigningKey.file | quote }}{{ else }}"/run/reeve-secrets/jwt/signing-key"{{ end }}
{{- end }}
{{- if include "reeve.secret.mode" (dict "root" $r "id" "oidc-state") }}
{{- if $r.Values.secrets.oidcStateSigningKey.ref }}
- name: Authentication__Oidc__StateSigningKey_REF
  value: {{ $r.Values.secrets.oidcStateSigningKey.ref | quote }}
{{- else }}
- name: Authentication__Oidc__StateSigningKey_FILE
  value: {{ if $r.Values.secrets.oidcStateSigningKey.file }}{{ $r.Values.secrets.oidcStateSigningKey.file | quote }}{{ else }}"/run/reeve-secrets/oidc-state/signing-key"{{ end }}
{{- end }}
{{- end }}
{{ include "reeve.clusterAsk.env" $r }}
{{- end }}
{{- if $r.Values.secrets.bootstrapAdminPassword.ref }}
- name: BootstrapAdmin__InitialPassword_REF
  value: {{ $r.Values.secrets.bootstrapAdminPassword.ref | quote }}
{{- else }}
- name: BootstrapAdmin__InitialPassword_FILE
  value: {{ if $r.Values.secrets.bootstrapAdminPassword.file }}{{ $r.Values.secrets.bootstrapAdminPassword.file | quote }}{{ else }}"/run/reeve-secrets/bootstrap/password"{{ end }}
{{- end }}
{{- $kekMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek") -}}
{{- if $kekMode }}
- name: {{ if eq $kekMode "ref" }}DataProtection__Kek_REF{{ else }}DataProtection__Kek_FILE{{ end }}
  value: {{ if eq $kekMode "ref" }}{{ $r.Values.dataProtection.kek.ref | quote }}{{ else if $r.Values.dataProtection.kek.file }}{{ $r.Values.dataProtection.kek.file | quote }}{{ else }}"/run/reeve-secrets/dataprotection-kek/kek"{{ end }}
{{- end }}
{{- $kekPreviousMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek-previous") -}}
{{- if $kekPreviousMode }}
- name: {{ if eq $kekPreviousMode "ref" }}DataProtection__KekPrevious_REF{{ else }}DataProtection__KekPrevious_FILE{{ end }}
  value: {{ if eq $kekPreviousMode "ref" }}{{ $r.Values.dataProtection.kekPrevious.ref | quote }}{{ else if $r.Values.dataProtection.kekPrevious.file }}{{ $r.Values.dataProtection.kekPrevious.file | quote }}{{ else }}"/run/reeve-secrets/dataprotection-kek-previous/kek"{{ end }}
{{- end }}
{{- end -}}

{{- define "reeve.backend.secretProviderEnv" -}}
{{- $_ := include "reeve.secrets.validateSources" . -}}
{{- range $i, $provider := .Values.secretProviders }}
- name: SecretProviders__{{ $i }}__Id
  value: {{ $provider.id | quote }}
- name: SecretProviders__{{ $i }}__Type
  value: {{ $provider.type | quote }}
- name: SecretProviders__{{ $i }}__Parameters__Address
  value: {{ $provider.parameters.address | quote }}
- name: SecretProviders__{{ $i }}__Parameters__KvMount
  value: {{ $provider.parameters.kvMount | quote }}
{{- with $provider.parameters.namespace }}
- name: SecretProviders__{{ $i }}__Parameters__Namespace
  value: {{ . | quote }}
{{- end }}
{{- with $provider.parameters.allowedPrefixes }}{{- range $j, $prefix := . }}
- name: SecretProviders__{{ $i }}__Parameters__AllowedPrefixes__{{ $j }}
  value: {{ $prefix | quote }}
{{- end }}{{- end }}
{{- with $provider.parameters.caBundle }}
- name: SecretProviders__{{ $i }}__Parameters__CaBundle
  value: "/run/reeve-secret-providers/{{ $i }}/ca/{{ .key }}"
{{- end }}
{{- $a := $provider.parameters.auth }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Method
  value: {{ $a.method | quote }}
{{- if eq $a.method "kubernetes" }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Kubernetes__MountPath
  value: {{ default "kubernetes" $a.kubernetes.mountPath | quote }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Kubernetes__Role
  value: {{ $a.kubernetes.role | quote }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Kubernetes__Audience
  value: {{ $a.kubernetes.audience | quote }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Kubernetes__ServiceAccountTokenFile
  value: "/run/reeve-secret-providers/{{ $i }}/token/token"
{{- else if eq $a.method "approle" }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__AppRole__RoleId__File
  value: "/run/reeve-secret-providers/{{ $i }}/approle/role-id"
- name: SecretProviders__{{ $i }}__Parameters__Auth__AppRole__SecretId__File
  value: "/run/reeve-secret-providers/{{ $i }}/approle/secret-id"
{{- else }}
- name: SecretProviders__{{ $i }}__Parameters__Auth__Token__File
  value: "/run/reeve-secret-providers/{{ $i }}/token/token"
{{- end }}
{{- end }}
{{- end -}}

{{- define "reeve.backend.secretProviderMounts" -}}
{{- range $i, $provider := .Values.secretProviders }}
{{- with $provider.parameters.caBundle }}
- name: secret-provider-{{ $i }}-ca
  mountPath: /run/reeve-secret-providers/{{ $i }}/ca
  readOnly: true
{{- end }}
{{- if eq $provider.parameters.auth.method "kubernetes" }}
- name: secret-provider-{{ $i }}-token
  mountPath: /run/reeve-secret-providers/{{ $i }}/token
  readOnly: true
{{- else if eq $provider.parameters.auth.method "approle" }}
- name: secret-provider-{{ $i }}-approle
  mountPath: /run/reeve-secret-providers/{{ $i }}/approle
  readOnly: true
{{- else }}
- name: secret-provider-{{ $i }}-token
  mountPath: /run/reeve-secret-providers/{{ $i }}/token
  readOnly: true
{{- end }}
{{- end }}
{{- end -}}

{{- define "reeve.backend.secretProviderVolumes" -}}
{{- range $i, $provider := .Values.secretProviders }}
{{- with $provider.parameters.caBundle }}
- name: secret-provider-{{ $i }}-ca
  {{- if .configMap }}
  configMap:
    name: {{ .configMap | quote }}
    items:
      - key: {{ .key | quote }}
        path: {{ .key | quote }}
  {{- else }}
  secret:
    secretName: {{ .secret | quote }}
    items:
      - key: {{ .key | quote }}
        path: {{ .key | quote }}
  {{- end }}
{{- end }}
{{- $auth := $provider.parameters.auth }}
{{- if eq $auth.method "kubernetes" }}
- name: secret-provider-{{ $i }}-token
  projected:
    sources:
      - serviceAccountToken:
          path: token
          audience: {{ $auth.kubernetes.audience | quote }}
          expirationSeconds: {{ default 3600 $auth.kubernetes.expirationSeconds }}
{{- else if eq $auth.method "approle" }}
- name: secret-provider-{{ $i }}-approle
  projected:
    sources:
      - secret:
          name: {{ $auth.approle.roleId.existingSecret.name | quote }}
          items:
            - key: {{ $auth.approle.roleId.existingSecret.key | quote }}
              path: role-id
      - secret:
          name: {{ $auth.approle.secretId.existingSecret.name | quote }}
          items:
            - key: {{ $auth.approle.secretId.existingSecret.key | quote }}
              path: secret-id
{{- else }}
- name: secret-provider-{{ $i }}-token
  secret:
    secretName: {{ $auth.token.existingSecret.name | quote }}
    items:
      - key: {{ $auth.token.existingSecret.key | quote }}
        path: token
{{- end }}
{{- end }}
{{- end -}}

{{- define "reeve.backend.hostSecretMounts" -}}
{{- $r := .root -}}
{{- include "reeve.backend.secretProviderMounts" $r -}}
{{- if and (include "reeve.database.passwordConfigured" $r) (not $r.Values.database.password.file) (not $r.Values.database.password.ref) }}
- name: secret-database-password
  mountPath: /run/reeve-secrets/database-password
  readOnly: true
{{- end }}
{{- if .serving }}
{{- if and (not $r.Values.secrets.jwtSigningKey.file) (not $r.Values.secrets.jwtSigningKey.ref) }}
- name: secret-jwt
  mountPath: /run/reeve-secrets/jwt
  readOnly: true
{{- end }}
{{- $oidcStateMode := include "reeve.secret.mode" (dict "root" $r "id" "oidc-state") -}}
{{- if and $oidcStateMode (ne $oidcStateMode "ref") (not $r.Values.secrets.oidcStateSigningKey.file) }}
- name: secret-oidc-state
  mountPath: /run/reeve-secrets/oidc-state
  readOnly: true
{{- end }}
{{- range $item := include "reeve.clusterAsk.mounted" $r | fromYamlArray }}
- name: secret-{{ $item.id }}
  mountPath: /run/reeve-secrets/{{ $item.id }}
  readOnly: true
{{- end }}
{{- end }}
{{- if and (not $r.Values.secrets.bootstrapAdminPassword.file) (not $r.Values.secrets.bootstrapAdminPassword.ref) }}
- name: secret-bootstrap
  mountPath: /run/reeve-secrets/bootstrap
  readOnly: true
{{- end }}
{{- $kekMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek") -}}
{{- if and $kekMode (not (or (eq $kekMode "ref") $r.Values.dataProtection.kek.file)) }}
- name: secret-dataprotection-kek
  mountPath: /run/reeve-secrets/dataprotection-kek
  readOnly: true
{{- end }}
{{- $kekPreviousMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek-previous") -}}
{{- if and $kekPreviousMode (not (or (eq $kekPreviousMode "ref") $r.Values.dataProtection.kekPrevious.file)) }}
- name: secret-dataprotection-kek-previous
  mountPath: /run/reeve-secrets/dataprotection-kek-previous
  readOnly: true
{{- end }}
{{- end -}}

{{- define "reeve.backend.hostSecretVolumes" -}}
{{- $r := .root -}}
{{- $full := include "reeve.fullname" $r -}}
{{- include "reeve.backend.secretProviderVolumes" $r -}}
{{- if and (include "reeve.database.passwordConfigured" $r) (not $r.Values.database.password.file) (not $r.Values.database.password.ref) }}
- name: secret-database-password
  secret:
    secretName: {{ if .migration }}{{ include "reeve.backend.migrationDatabaseSecretName" (dict "root" $r) }}{{ else }}{{ include "reeve.database.passwordSecretName" $r }}{{ end }}
    items:
      - key: {{ if and .migration (eq (include "reeve.backend.migrationDatabaseSecretName" (dict "root" $r)) (printf "%s-db-migrate-database" $full)) }}password{{ else }}{{ include "reeve.database.passwordSecretKey" $r }}{{ end }}
        path: password
{{- end }}
{{- if .serving }}
{{- if and (not $r.Values.secrets.jwtSigningKey.file) (not $r.Values.secrets.jwtSigningKey.ref) }}
- name: secret-jwt
  secret:
    secretName: {{ include "reeve.secret.name" (dict "root" $r "source" $r.Values.secrets.jwtSigningKey "fallback" (printf "%s-jwt" $full) "existingName" $r.Values.secrets.jwtSigningKey.existingSecret) }}
    items:
      - key: {{ include "reeve.secret.key" (dict "source" $r.Values.secrets.jwtSigningKey "fallback" "signing-key") }}
        path: signing-key
{{- end }}
{{- $oidcStateMode := include "reeve.secret.mode" (dict "root" $r "id" "oidc-state") -}}
{{- if and $oidcStateMode (ne $oidcStateMode "ref") (not $r.Values.secrets.oidcStateSigningKey.file) }}
- name: secret-oidc-state
  secret:
    secretName: {{ include "reeve.secret.name" (dict "root" $r "source" $r.Values.secrets.oidcStateSigningKey "fallback" (printf "%s-oidc-state" $full) "existingName" $r.Values.secrets.oidcStateSigningKey.existingSecret) }}
    items:
      - key: {{ include "reeve.secret.key" (dict "source" $r.Values.secrets.oidcStateSigningKey "fallback" "signing-key") }}
        path: signing-key
{{- end }}
{{- range $item := include "reeve.clusterAsk.mounted" $r | fromYamlArray }}
- name: secret-{{ $item.id }}
  secret:
    secretName: {{ include "reeve.secret.name" (dict "root" $r "source" $item.source "fallback" (printf "%s-%s" $full $item.id) "existingName" "") }}
    items:
      - key: {{ include "reeve.secret.key" (dict "source" $item.source "fallback" "key") }}
        path: key
{{- end }}
{{- end }}
{{- if and (not $r.Values.secrets.bootstrapAdminPassword.file) (not $r.Values.secrets.bootstrapAdminPassword.ref) }}
- name: secret-bootstrap
  secret:
    secretName: {{ if .migration }}{{ include "reeve.backend.migrationBootstrapSecretName" (dict "root" $r) }}{{ else }}{{ include "reeve.secret.name" (dict "root" $r "source" $r.Values.secrets.bootstrapAdminPassword "fallback" (printf "%s-bootstrap" $full) "existingName" $r.Values.secrets.bootstrapAdminPassword.existingSecret) }}{{ end }}
    items:
      - key: {{ if and .migration (eq (include "reeve.backend.migrationBootstrapSecretName" (dict "root" $r)) (printf "%s-db-migrate-bootstrap" $full)) }}password{{ else }}{{ include "reeve.secret.key" (dict "source" $r.Values.secrets.bootstrapAdminPassword "fallback" "password") }}{{ end }}
        path: password
{{- end }}
{{- $kekMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek") -}}
{{- if and $kekMode (not (or (eq $kekMode "ref") $r.Values.dataProtection.kek.file)) }}
- name: secret-dataprotection-kek
  secret:
    secretName: {{ include "reeve.secret.name" (dict "root" $r "source" $r.Values.dataProtection.kek "fallback" (printf "%s-dataprotection-kek" $full) "existingName" "") }}
    items:
      - key: {{ include "reeve.secret.key" (dict "source" $r.Values.dataProtection.kek "fallback" "kek") }}
        path: kek
{{- end }}
{{- $kekPreviousMode := include "reeve.secret.mode" (dict "root" $r "id" "dataprotection-kek-previous") -}}
{{- if and $kekPreviousMode (not (or (eq $kekPreviousMode "ref") $r.Values.dataProtection.kekPrevious.file)) }}
- name: secret-dataprotection-kek-previous
  secret:
    secretName: {{ include "reeve.secret.name" (dict "root" $r "source" $r.Values.dataProtection.kekPrevious "fallback" (printf "%s-dataprotection-kek-previous" $full) "existingName" "") }}
    items:
      - key: {{ include "reeve.secret.key" (dict "source" $r.Values.dataProtection.kekPrevious "fallback" "kek") }}
        path: kek
{{- end }}
{{- end -}}

{{/*
Return the PostgreSQL connection string based on whether we use internal or external database.
When postgresql.external.useCnpgSecret=true, all parts (host/port/db/user/password) come from
env vars sourced from the CNPG-generated *-app secret instead of values, so the chart does not
need to hard-code them.
*/}}
{{- define "reeve.postgresql.connectionString" -}}
{{- if .Values.postgresql.external.useCnpgSecret }}
Host=$(DB_HOST);Port=$(DB_PORT);Database=$(DB_NAME);Username=$(DB_USER);Password=
{{- else }}
Host={{ .Values.postgresql.external.host }};Port={{ include "reeve.postgresql.port" . }};Database={{ .Values.postgresql.external.database }};Username={{ .Values.postgresql.external.username }};Password=
{{- end }}
{{- end }}

{{/*
Env vars that source individual DB connection parts from a CNPG *-app secret.
Rendered into backend Deployment and the migration Job when
postgresql.external.useCnpgSecret=true. The names match $(...) placeholders
in reeve.postgresql.connectionString.
*/}}
{{- define "reeve.postgresql.cnpgEnv" -}}
- name: DB_HOST
  valueFrom:
    secretKeyRef:
      name: {{ .Values.postgresql.external.existingSecret }}
      key: host
- name: DB_PORT
  valueFrom:
    secretKeyRef:
      name: {{ .Values.postgresql.external.existingSecret }}
      key: port
- name: DB_NAME
  valueFrom:
    secretKeyRef:
      name: {{ .Values.postgresql.external.existingSecret }}
      key: dbname
- name: DB_USER
  valueFrom:
    secretKeyRef:
      name: {{ .Values.postgresql.external.existingSecret }}
      key: user
{{- end }}

{{/*
Return the read-only replica connection string. Mirrors reeve.postgresql.connectionString
but targets the read replica host (CNPG "<cluster>-ro"). The replica differs by HOST ONLY:
port/dbname/user/password are reused from the same CNPG secret (cnpgEnv) or the same
external values/POSTGRES_PASSWORD. Only referenced when postgresql.external.readReplica.enabled.
*/}}
{{- define "reeve.postgresql.replicaConnectionString" -}}
{{- if .Values.postgresql.external.useCnpgSecret }}
Host=$(DB_HOST_RO);Port=$(DB_PORT);Database=$(DB_NAME);Username=$(DB_USER);Password=
{{- else }}
Host={{ .Values.postgresql.external.readReplica.host }};Port={{ include "reeve.postgresql.port" . }};Database={{ .Values.postgresql.external.database }};Username={{ .Values.postgresql.external.username }};Password=
{{- end }}
{{- end }}

{{/*
Extra env var carrying the read-replica host as a literal, sourced from values
(the CNPG *-app secret only carries the primary host). Rendered alongside cnpgEnv
when readReplica.enabled AND useCnpgSecret. Matches the $(DB_HOST_RO) placeholder
in reeve.postgresql.replicaConnectionString.
*/}}
{{- define "reeve.postgresql.replicaEnv" -}}
- name: DB_HOST_RO
  value: {{ .Values.postgresql.external.readReplica.host | quote }}
{{- end }}

{{/*
The Redis endpoint the backend uses: the built-in Service, or the configured external server.
*/}}
{{- define "reeve.redis.host" -}}
{{- if .Values.redis.builtin.enabled }}redis{{ else }}{{ .Values.redis.external.host }}{{ end -}}
{{- end }}

{{- define "reeve.postgresql.port" -}}
{{ .Values.postgresql.external.port -}}
{{- end }}

{{- define "reeve.redis.port" -}}
{{- if .Values.redis.builtin.enabled }}6379{{ else }}{{ .Values.redis.external.port }}{{ end -}}
{{- end }}

{{/*
The backend's Redis connection string. The password is added by the backend from Redis__Password_FILE.
abortConnect=false lets the client keep retrying a Redis that is still starting instead of failing the boot.
*/}}
{{- define "reeve.redis.connectionString" -}}
{{ include "reeve.redis.host" . }}:{{ include "reeve.redis.port" . }},abortConnect=false
{{- end }}

{{/*
Holds the backend pod until Redis answers PING, so a Redis still starting is not a failed boot (two engage safe
mode). It authenticates with the backend's own password file, through REDISCLI_AUTH rather than the command line.
*/}}
{{- define "reeve.redis.waitInitContainer" -}}
{{- $auth := include "reeve.redis.passwordEnabled" . -}}
{{- $secretMount := and $auth (include "reeve.redis.passwordMountNeeded" .) -}}
- name: wait-for-redis
  image: {{ required "redis.waitImage is required" .Values.redis.waitImage | quote }}
  {{- with .Values.securityContext }}
  securityContext:
    {{- toYaml . | nindent 4 }}
  {{- end }}
  command:
    - sh
    - -c
    - |
      redis_ping() {
        if [ -n "${REDIS_AUTH_FILE:-}" ]; then
          REDISCLI_AUTH="$(cat "$REDIS_AUTH_FILE")" || return 1
          export REDISCLI_AUTH
        fi
        redis-cli -h "$REDIS_HOST" -p "$REDIS_PORT" -t 5 PING 2>&1
      }
      until reply="$(redis_ping)" && [ "$reply" = PONG ]; do
        echo "waiting for redis at $REDIS_HOST:$REDIS_PORT: $reply"
        sleep 2
      done
  env:
    - name: REDIS_HOST
      value: {{ include "reeve.redis.host" . | quote }}
    - name: REDIS_PORT
      value: {{ include "reeve.redis.port" . | quote }}
    {{- if $auth }}
    - name: REDIS_AUTH_FILE
      value: {{ include "reeve.redis.passwordFile" . | quote }}
    {{- end }}
  {{- if $secretMount }}
  volumeMounts:
    - name: redis-password
      mountPath: /run/reeve-secrets/redis
      readOnly: true
  {{- else if and $auth .Values.backend.extraVolumeMounts }}
  volumeMounts:
    {{- toYaml .Values.backend.extraVolumeMounts | nindent 4 }}
  {{- end }}
{{- end }}

{{- define "reeve.redis.passwordSource" -}}
{{- $source := .Values.redis.external.passwordSource | default dict -}}
{{- if .Values.redis.builtin.enabled -}}
{{- $builtin := .Values.redis.builtin.passwordSource | default dict -}}
{{- if or $builtin.file $builtin.ref -}}{{- fail "redis.builtin.passwordSource takes value, existingSecret or externalSecret: the built-in Redis server mounts the same Secret as the backend, so file and ref are refused." -}}{{- end -}}
{{- if or $builtin.value $builtin.existingSecret $builtin.externalSecret -}}
{{ toYaml $builtin }}
{{- else if .Values.redis.builtin.allowNoPassword -}}
{}
{{- else -}}
{{ toYaml (dict "value" (include "reeve.redis.generatedPassword" .)) }}
{{- end -}}
{{- else if or $source.value $source.existingSecret $source.externalSecret $source.file -}}
{{ toYaml $source }}
{{- else if .Values.redis.external.existingSecret -}}
{{ toYaml (dict "existingSecret" (dict "name" .Values.redis.external.existingSecret "key" (.Values.redis.external.existingSecretPasswordKey | default "password"))) }}
{{- else if .Values.redis.external.password -}}
{{ toYaml (dict "value" .Values.redis.external.password) }}
{{- else -}}
{}
{{- end -}}
{{- end -}}

{{- /*
The built-in Redis holds the session store, so it is never left open: with no passwordSource the chart generates a
password once, keeps it in the <fullname>-redis Secret and reads it back on upgrade. The value is memoised on .Values
so every template in one render sees the same password. Under ArgoCD (and any `helm template` renderer) lookup returns
nothing and a new password would be minted on every sync, so the chart refuses and asks for a passwordSource instead.
*/ -}}
{{- define "reeve.redis.generatedPassword" -}}
{{- if not (hasKey .Values.redis.builtin "generatedPassword") -}}
{{- if .Values.argocd.enabled -}}
{{- fail (printf "redis.builtin is enabled with argocd.enabled=true and no redis.builtin.passwordSource.\nThe built-in Redis holds the session store and is not run without a password. Under ArgoCD `lookup` returns nothing, so the chart cannot keep a generated password across syncs.\nCreate it out of band (never commit it):\n  kubectl -n %s create secret generic %s-redis-auth --from-literal=password=\"$(openssl rand -hex 32)\"\nthen set:\n  redis:\n    builtin:\n      passwordSource:\n        existingSecret: { name: %s-redis-auth, key: password }\nor set redis.builtin.allowNoPassword=true to run it open (not recommended)." .Release.Namespace (include "reeve.fullname" .) (include "reeve.fullname" .)) -}}
{{- end -}}
{{- $existing := lookup "v1" "Secret" .Release.Namespace (printf "%s-redis" (include "reeve.fullname" .)) -}}
{{- $password := "" -}}
{{- if and $existing $existing.data (index $existing.data "password") -}}
{{- $password = index $existing.data "password" | b64dec -}}
{{- else -}}
{{- $password = randAlphaNum 48 -}}
{{- end -}}
{{- $_ := set .Values.redis.builtin "generatedPassword" $password -}}
{{- end -}}
{{- .Values.redis.builtin.generatedPassword -}}
{{- end -}}

{{- /*
The Ask relay key. With no keySource the chart generates one once, keeps it in the <fullname>-cluster-ask Secret and
reads it back on upgrade, memoised on .Values so every template in one render sees the same key. Under ArgoCD lookup
returns nothing and a new key would be minted on every sync, so the chart refuses and asks for a keySource instead.
*/ -}}
{{- define "reeve.clusterAsk.keySource" -}}
{{- $source := .Values.cluster.ask.keySource | default dict -}}
{{- if or $source.value $source.existingSecret $source.externalSecret $source.file $source.ref -}}
{{ toYaml $source }}
{{- else if .Values.cluster.ask.allowNoKey -}}
{}
{{- else -}}
{{ toYaml (dict "value" (include "reeve.clusterAsk.generatedKey" .)) }}
{{- end -}}
{{- end -}}

{{- define "reeve.clusterAsk.generatedKey" -}}
{{- if not (hasKey .Values.cluster.ask "generatedKey") -}}
{{- if .Values.argocd.enabled -}}
{{- fail (printf "argocd.enabled=true and no cluster.ask.keySource.\nThe replicas authenticate their Ask relay over Redis with a shared key, and the chart does not run it unauthenticated. Under ArgoCD `lookup` returns nothing, so the chart cannot keep a generated key across syncs.\nCreate it out of band (never commit it):\n  kubectl -n %s create secret generic %s-cluster-ask-auth --from-literal=key=\"$(openssl rand -hex 32)\"\nthen set:\n  cluster:\n    ask:\n      keySource:\n        existingSecret: { name: %s-cluster-ask-auth, key: key }\nor set cluster.ask.allowNoKey=true to run the relay unauthenticated (not recommended)." .Release.Namespace (include "reeve.fullname" .) (include "reeve.fullname" .)) -}}
{{- end -}}
{{- $existing := lookup "v1" "Secret" .Release.Namespace (printf "%s-cluster-ask" (include "reeve.fullname" .)) -}}
{{- $key := "" -}}
{{- if and $existing $existing.data (index $existing.data "key") -}}
{{- $key = index $existing.data "key" | b64dec -}}
{{- else -}}
{{- $key = randAlphaNum 64 -}}
{{- end -}}
{{- $_ := set .Values.cluster.ask "generatedKey" $key -}}
{{- end -}}
{{- .Values.cluster.ask.generatedKey -}}
{{- end -}}

{{- /*
The Ask key and the previous key that the backend reads from a mounted Secret: a list of {id, source}.
*/ -}}
{{- define "reeve.clusterAsk.mounted" -}}
{{- $items := list -}}
{{- range $pair := list (list "cluster-ask" "cluster-ask-key" (include "reeve.clusterAsk.keySource" . | fromYaml)) (list "cluster-ask-previous" "cluster-ask-previous-key" (.Values.cluster.ask.previousKeySource | default dict)) -}}
{{- $mode := include "reeve.secret.mode" (dict "root" $ "id" (index $pair 1)) -}}
{{- if and $mode (ne $mode "ref") (ne $mode "file") -}}
{{- $items = append $items (dict "id" (index $pair 0) "source" (index $pair 2)) -}}
{{- end -}}
{{- end -}}
{{ toYaml $items }}
{{- end -}}

{{- define "reeve.clusterAsk.env" -}}
{{- $askMode := include "reeve.secret.mode" (dict "root" . "id" "cluster-ask-key") -}}
{{- $askSource := include "reeve.clusterAsk.keySource" . | fromYaml -}}
{{- if $askMode }}
- name: Cluster__Redis__AskAuthenticationKey_{{ if eq $askMode "ref" }}REF{{ else }}FILE{{ end }}
  value: {{ if eq $askMode "ref" }}{{ $askSource.ref | quote }}{{ else if eq $askMode "file" }}{{ $askSource.file | quote }}{{ else }}"/run/reeve-secrets/cluster-ask/key"{{ end }}
{{- else }}
- name: Cluster__Redis__AllowNoAskAuthenticationKey
  value: "true"
{{- end }}
{{- $previousMode := include "reeve.secret.mode" (dict "root" . "id" "cluster-ask-previous-key") -}}
{{- $previousSource := .Values.cluster.ask.previousKeySource | default dict -}}
{{- if $previousMode }}
- name: Cluster__Redis__AskAuthenticationPreviousKey_{{ if eq $previousMode "ref" }}REF{{ else }}FILE{{ end }}
  value: {{ if eq $previousMode "ref" }}{{ $previousSource.ref | quote }}{{ else if eq $previousMode "file" }}{{ $previousSource.file | quote }}{{ else }}"/run/reeve-secrets/cluster-ask-previous/key"{{ end }}
{{- end }}
{{- if .Values.cluster.ask.acceptUnauthenticated }}
- name: Cluster__Redis__AcceptUnauthenticatedAsks
  value: "true"
{{- end }}
{{- end -}}

{{- define "reeve.redis.passwordSecretName" -}}
{{- $source := include "reeve.redis.passwordSource" . | fromYaml -}}
{{ include "reeve.secret.name" (dict "root" . "source" $source "fallback" (printf "%s-redis" (include "reeve.fullname" .)) "existingName" "") }}
{{- end -}}

{{- define "reeve.redis.passwordSecretKey" -}}
{{- $source := include "reeve.redis.passwordSource" . | fromYaml -}}
{{ include "reeve.secret.key" (dict "source" $source "fallback" "password") }}
{{- end -}}

{{- define "reeve.redis.passwordFile" -}}
{{- $source := include "reeve.redis.passwordSource" . | fromYaml -}}
{{- if $source.file }}{{ $source.file }}{{ else }}/run/reeve-secrets/redis/password{{ end -}}
{{- end -}}

{{- define "reeve.redis.passwordEnabled" -}}
{{- $source := include "reeve.redis.passwordSource" . | fromYaml -}}
{{- if or $source.value $source.existingSecret $source.externalSecret $source.file }}true{{ end -}}
{{- end -}}

{{- define "reeve.redis.passwordMountNeeded" -}}
{{- $source := include "reeve.redis.passwordSource" . | fromYaml -}}
{{- if and (include "reeve.redis.passwordEnabled" .) (not $source.file) }}true{{ end -}}
{{- end -}}

{{- define "reeve.metrics.bearerTokenSource" -}}
{{- $source := .Values.metrics.bearerTokenSource | default dict -}}
{{- if or $source.value $source.existingSecret $source.externalSecret $source.file -}}
{{ toYaml $source }}
{{- else if .Values.metrics.bearerToken -}}
{{ toYaml (dict "value" .Values.metrics.bearerToken) }}
{{- else -}}
{}
{{- end -}}
{{- end -}}

{{- define "reeve.metrics.bearerTokenEnabled" -}}
{{- $source := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{- if or $source.value $source.existingSecret $source.externalSecret $source.file }}true{{ end -}}
{{- end -}}

{{- define "reeve.metrics.bearerTokenMountNeeded" -}}
{{- $source := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{- if and (include "reeve.metrics.bearerTokenEnabled" .) (not $source.file) }}true{{ end -}}
{{- end -}}

{{- define "reeve.metrics.bearerTokenSecretName" -}}
{{- $source := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{ include "reeve.secret.name" (dict "root" . "source" $source "fallback" (printf "%s-metrics" (include "reeve.fullname" .)) "existingName" "") }}
{{- end -}}

{{- define "reeve.metrics.bearerTokenSecretKey" -}}
{{- $source := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{ include "reeve.secret.key" (dict "source" $source "fallback" "bearer-token") }}
{{- end -}}

{{- define "reeve.metrics.bearerTokenFile" -}}
{{- $source := include "reeve.metrics.bearerTokenSource" . | fromYaml -}}
{{- if $source.file }}{{ $source.file }}{{ else }}/run/reeve-secrets/metrics/bearer-token{{ end -}}
{{- end -}}

{{- define "reeve.matterBridge.tokenSource" -}}
{{- $s := .Values.adapters.matterBridge.workloadTokenSource | default dict -}}
{{- if or $s.value $s.existingSecret $s.externalSecret $s.file -}}{{ toYaml $s }}
{{- else if .Values.adapters.matterBridge.workloadTokenSecret -}}{{ toYaml (dict "existingSecret" (dict "name" .Values.adapters.matterBridge.workloadTokenSecret "key" .Values.adapters.matterBridge.workloadTokenSecretKey)) }}
{{- else -}}{{ toYaml dict }}{{- end -}}
{{- end -}}
{{- define "reeve.matterBridge.tokenFile" -}}
{{- $s := include "reeve.matterBridge.tokenSource" . | fromYaml -}}
{{- if $s.file }}{{ $s.file }}{{ else }}/run/reeve-secrets/matter-bridge/token{{ end -}}
{{- end -}}
{{- define "reeve.matterBridge.tokenMountNeeded" -}}
{{- $mode := include "reeve.secret.mode" (dict "root" . "id" "matter-token") -}}
{{- if and (ne $mode "file") (or (ne $mode "") .Values.adapters.matterBridge.enabled) }}true{{ end -}}
{{- end -}}
{{- define "reeve.matterBridge.dacKeySource" -}}
{{- if not .Values.adapters.matterBridge.enabled -}}{{ toYaml dict }}
{{- else -}}
{{- $s := .Values.adapters.matterBridge.dacKeySource | default dict -}}
{{- if or $s.value $s.existingSecret $s.externalSecret $s.file -}}{{ toYaml $s }}{{- else -}}{{ toYaml dict }}{{- end -}}
{{- end -}}
{{- end -}}
{{- define "reeve.matterBridge.dacKeyFile" -}}
{{- $s := include "reeve.matterBridge.dacKeySource" . | fromYaml -}}
{{- if $s.file }}{{ $s.file }}{{ else }}/run/reeve-secrets/matter-dac-key/dac-key{{ end -}}
{{- end -}}
{{- define "reeve.matterBridge.dacKeyMountNeeded" -}}
{{- $mode := include "reeve.secret.mode" (dict "root" . "id" "matter-dac-key") -}}
{{- if and .Values.adapters.matterBridge.enabled (ne $mode "") (ne $mode "file") }}true{{ end -}}
{{- end -}}
{{- define "reeve.matterBridge.dacKeyConfigured" -}}
{{- $mode := include "reeve.secret.mode" (dict "root" . "id" "matter-dac-key") -}}
{{- if and .Values.adapters.matterBridge.enabled (ne $mode "") }}true{{ end -}}
{{- end -}}

{{- define "reeve.mediaPlane.passwordSource" -}}
{{- $s := .Values.cameras.mediaPlane.auth.passwordSource | default dict -}}
{{- if or $s.value $s.existingSecret $s.externalSecret $s.file -}}{{ toYaml $s }}
{{- else if .Values.cameras.mediaPlane.auth.existingSecret -}}{{ toYaml (dict "existingSecret" (dict "name" .Values.cameras.mediaPlane.auth.existingSecret "key" .Values.cameras.mediaPlane.auth.existingSecretKey)) }}
{{- else if .Values.cameras.mediaPlane.auth.password -}}{{ toYaml (dict "value" .Values.cameras.mediaPlane.auth.password) }}
{{- else -}}{{ toYaml dict }}{{- end -}}
{{- end -}}
{{- define "reeve.mediaPlane.ingestSource" -}}
{{- $s := .Values.cameras.mediaPlane.ingest.secretSource | default dict -}}
{{- if or $s.value $s.existingSecret $s.externalSecret $s.file -}}{{ toYaml $s }}
{{- else if .Values.cameras.mediaPlane.ingest.existingSecret -}}{{ toYaml (dict "existingSecret" (dict "name" .Values.cameras.mediaPlane.ingest.existingSecret "key" .Values.cameras.mediaPlane.ingest.existingSecretKey)) }}
{{- else if .Values.cameras.mediaPlane.ingest.secret -}}{{ toYaml (dict "value" .Values.cameras.mediaPlane.ingest.secret) }}
{{- else -}}{{ toYaml dict }}{{- end -}}
{{- end -}}
{{- define "reeve.mediaPlane.passwordFile" -}}
{{- $s := include "reeve.mediaPlane.passwordSource" . | fromYaml -}}
{{- if $s.file }}{{ $s.file }}{{ else }}/run/reeve-secrets/media-plane/password{{ end -}}
{{- end -}}
{{- define "reeve.mediaPlane.ingestFile" -}}
{{- $s := include "reeve.mediaPlane.ingestSource" . | fromYaml -}}
{{- if $s.file }}{{ $s.file }}{{ else }}/run/reeve-secrets/media-plane-ingest/ingest-secret{{ end -}}
{{- end -}}
{{- define "reeve.mediaPlane.passwordMountNeeded" -}}
{{- $s := include "reeve.mediaPlane.passwordSource" . | fromYaml -}}
{{- if and (not $s.file) (or $s.value $s.existingSecret $s.externalSecret) }}true{{ end -}}
{{- end -}}
{{- define "reeve.mediaPlane.ingestMountNeeded" -}}
{{- $s := include "reeve.mediaPlane.ingestSource" . | fromYaml -}}
{{- if and (not $s.file) (or $s.value $s.existingSecret $s.externalSecret) }}true{{ end -}}
{{- end -}}

{{/*
The built-in Redis's maxmemory as redis.conf is given it: a size string as written, a number (which a values file
hands over as a float) as a whole number of bytes, so Redis never reads 2.68435456e+08. Defaults to "256mb".
*/}}
{{- define "reeve.redis.builtinMaxmemory" -}}
{{- $raw := .Values.redis.builtin.maxmemory | default "256mb" -}}
{{- if or (kindIs "float64" $raw) (kindIs "int64" $raw) (kindIs "int" $raw) -}}
{{- include "reeve.wholeNumber" (dict "key" "redis.builtin.maxmemory" "value" $raw) -}}
{{- else -}}
{{- $raw | toString | trim -}}
{{- end -}}
{{- end }}

{{/*
The built-in Redis's maxmemory in bytes, read from what reeve.redis.builtinMaxmemory gives redis.conf, the way Redis
reads it: k/m/g are powers of 1000, kb/mb/gb powers of 1024, a bare number is bytes, case does not matter. Refused
above 1 TiB, the most the backend's RedisMaxmemoryBytes accepts.
*/}}
{{- define "reeve.redis.builtinMaxmemoryBytes" -}}
{{- $raw := include "reeve.redis.builtinMaxmemory" . -}}
{{- $s := $raw | lower -}}
{{- if not (regexMatch "^[0-9]+(b|k|kb|m|mb|g|gb)?$" $s) -}}
{{- fail (printf "redis.builtin.maxmemory %q is not a size Redis accepts: a whole number optionally followed by b, k, kb, m, mb, g or gb (k/m/g are powers of 1000, kb/mb/gb powers of 1024)." $raw) -}}
{{- end -}}
{{- $digits := regexFind "^[0-9]+" $s -}}
{{- $unit := trimPrefix $digits $s -}}
{{- $multipliers := dict "" 1 "b" 1 "k" 1000 "kb" 1024 "m" 1000000 "mb" 1048576 "g" 1000000000 "gb" 1073741824 -}}
{{- $multiplier := get $multipliers $unit -}}
{{- /* Compared before multiplying, and on the digits as written, so a size too large for 64 bits cannot wrap under it. */ -}}
{{- $canonical := regexReplaceAll "^0+" $digits "" | default "0" -}}
{{- if or (ne (toString ($digits | int64)) $canonical) (gt ($digits | int64) (div 1099511627776 $multiplier)) -}}
{{- fail (printf "redis.builtin.maxmemory %q is above the 1099511627776 bytes (1 TiB) the backend accepts as RedisMaxmemoryBytes; set workloads.observationReplication.redisMaxmemoryBytes explicitly." $raw) -}}
{{- end -}}
{{- mul ($digits | int64) $multiplier -}}
{{- end }}

{{/*
A whole number from values, printed without the float formatting YAML numbers get (8388608 would otherwise print
as 8.388608e+06). Input: dict "key" <values path> "value" <value>, and optionally "min" and "max", which the
observation knobs take from the backend options' [Range] so a value it would refuse at start-up fails the render.
Also optional: "authority", who the bounds belong to, for the rare value the backend never sees.
*/}}
{{- define "reeve.wholeNumber" -}}
{{- $v := .value -}}
{{- $n := 0 -}}
{{- /* Whose range it is. Almost every caller's is the backend's; a value the backend never sees says so. */ -}}
{{- $whose := .authority | default "the backend accepts" -}}
{{- if or (kindIs "float64" $v) (kindIs "int64" $v) (kindIs "int" $v) -}}
{{- if or (ne (float64 (int64 $v)) (float64 $v)) (lt (int64 $v) 0) -}}
{{- fail (printf "%s must be a non-negative whole number, got %v" .key $v) -}}
{{- end -}}
{{- $n = int64 $v -}}
{{- else if regexMatch "^[0-9]+$" (toString $v | trim) -}}
{{- $n = toString $v | trim | int64 -}}
{{- /* A digit string too long for 64 bits converts to 0; it must be refused, not passed as 0. */ -}}
{{- if ne (toString $n) (regexReplaceAll "^0+" (toString $v | trim) "" | default "0") -}}
{{- fail (printf "%s is too large to be a whole number %s, got %q" .key $whose (toString $v)) -}}
{{- end -}}
{{- else -}}
{{- fail (printf "%s must be a non-negative whole number, got %q" .key (toString $v)) -}}
{{- end -}}
{{- if and (hasKey . "min") (lt (int64 $n) (int64 .min)) -}}
{{- fail (printf "%s must be at least %d, the least %s; got %d" .key (int64 .min) $whose (int64 $n)) -}}
{{- end -}}
{{- if and (hasKey . "max") (gt (int64 $n) (int64 .max)) -}}
{{- fail (printf "%s must be at most %d, the most %s; got %d" .key (int64 .max) $whose (int64 $n)) -}}
{{- end -}}
{{- $n -}}
{{- end }}

{{/*
Backend env for WorkloadObservationReplicationOptions (section Workloads:ObservationReplication). A value
left null is not rendered, so the options class default applies rather than an empty string.
RedisMaxmemoryBytes: an explicit value wins; otherwise the built-in Redis's maxmemory; otherwise
(external Redis) nothing, because the chart cannot know a Redis it did not configure.
*/}}
{{- define "reeve.observationReplication.env" -}}
{{- $o := .Values.workloads.observationReplication | default dict -}}
{{- if not (or (kindIs "invalid" $o.enabled) (eq (toString $o.enabled) "")) }}
- name: Workloads__ObservationReplication__Enabled
  value: {{ ternary "true" "false" (eq (toString $o.enabled) "true") | quote }}
{{- end }}
{{- /* key, option, and the [Range] min and max of WorkloadObservationReplicationOptions, which must stay in step */ -}}
{{- $keys := list
  (list "perStreamBudgetBytes" "PerStreamBudgetBytes" 1024 17179869184)
  (list "totalBudgetBytes" "TotalBudgetBytes" 1024 17179869184)
  (list "totalBudgetPercentOfMaxmemory" "TotalBudgetPercentOfMaxmemory" 1 100)
  (list "handoverGraceMilliseconds" "HandoverGraceMilliseconds" 1 300000)
  (list "pollIntervalMilliseconds" "PollIntervalMilliseconds" 50 10000)
  (list "idlePollIntervalMilliseconds" "IdlePollIntervalMilliseconds" 250 30000)
  (list "checkpointIntervalSeconds" "CheckpointIntervalSeconds" 5 3600)
  (list "dormantAfterHours" "DormantAfterHours" 1 8760) }}
{{- /* Parsed once here (trimmed, digits-only, range-checked) and reused below, so the cross-check compares
       the same numbers rendered rather than re-parsing the raw value a second, looser way. */ -}}
{{- $parsed := dict }}
{{- range $keys }}
{{- $v := index $o (index . 0) }}
{{- if not (or (kindIs "invalid" $v) (eq (toString $v) "")) }}
{{- $n := include "reeve.wholeNumber" (dict "key" (printf "workloads.observationReplication.%s" (index . 0)) "value" $v "min" (index . 2) "max" (index . 3)) }}
{{- $_ := set $parsed (index . 1) $n }}
- name: Workloads__ObservationReplication__{{ index . 1 }}
  value: {{ $n | quote }}
{{- end }}
{{- end }}
{{- $mode := $o.readerMode }}
{{- if not (or (kindIs "invalid" $mode) (eq (toString $mode) "")) }}
{{- if not (has (toString $mode) (list "Polling" "Interrupt" "Adaptive")) }}
{{- fail (printf "workloads.observationReplication.readerMode=%q is invalid. Must be one of: Polling, Interrupt, Adaptive." (toString $mode)) -}}
{{- end }}
{{- /* Only an explicit non-Polling mode rejects idle<poll; an unset mode resolves to Polling there. */ -}}
{{- if ne (toString $mode) "Polling" }}
{{- $idle := get $parsed "IdlePollIntervalMilliseconds" | default "5000" | int64 }}
{{- $poll := get $parsed "PollIntervalMilliseconds" | default "250" | int64 }}
{{- if lt $idle $poll }}
{{- fail (printf "workloads.observationReplication.idlePollIntervalMilliseconds=%d must not be less than pollIntervalMilliseconds=%d when readerMode=%q." $idle $poll (toString $mode)) -}}
{{- end }}
{{- end }}
- name: Workloads__ObservationReplication__ReaderMode
  value: {{ toString $mode | quote }}
{{- end }}
{{- $maxmemory := $o.redisMaxmemoryBytes }}
{{- if not (or (kindIs "invalid" $maxmemory) (eq (toString $maxmemory) "")) }}
- name: Workloads__ObservationReplication__RedisMaxmemoryBytes
  value: {{ include "reeve.wholeNumber" (dict "key" "workloads.observationReplication.redisMaxmemoryBytes" "value" $maxmemory "min" 0 "max" 1099511627776) | quote }}
{{- else if .Values.redis.builtin.enabled }}
- name: Workloads__ObservationReplication__RedisMaxmemoryBytes
  value: {{ include "reeve.redis.builtinMaxmemoryBytes" . | quote }}
{{- end }}
{{- end }}

{{/*
The FIXED well-known Matter-bridge workload instance id (MatterBridgeWellKnownIds.MatterBridge in the backend).
It is the {instanceId} URL segment the bridge session claims at the gateway and the token-binding target — it
MUST stay byte-identical to the backend constant. Not operator-tunable.
*/}}
{{- define "reeve.matterBridge.instanceGuid" -}}
a1b2c3d4-0003-4e5f-8a9b-000000000003
{{- end }}

{{/*
The in-cluster WS workload-gateway URL the matter-bridge sidecar dials. Reuses the SAME
backend Service the ingress/gateway convention exposes: ws://<fullname>-backend.<namespace>.svc:<port>/ws/workloads/<bridgeInstanceGuid>.
Override with adapters.matterBridge.gatewayUrl to point at an external/ingress gateway (e.g. wss://reeve.example/...).
*/}}
{{- define "reeve.matterBridge.gatewayUrl" -}}
{{- if .Values.adapters.matterBridge.gatewayUrl -}}
{{ .Values.adapters.matterBridge.gatewayUrl }}
{{- else -}}
ws://{{ include "reeve.backend.serviceName" . }}.{{ .Release.Namespace }}.svc:{{ .Values.service.backend.port }}/ws/workloads/{{ include "reeve.matterBridge.instanceGuid" . }}
{{- end -}}
{{- end }}

{{/*
The backend's HTTP origin the matter-bridge fetches camera media from once the backend has issued it a
media ticket. Deliberately the SAME Service as the session plane, differing only in
scheme and in having no path — the bridge asks on ws:// and fetches on http://, and both are in-cluster.

Override with adapters.matterBridge.backendUrl when the backend is reached through something else. Note
that the workload is never exposed to the world: this is an in-cluster origin, not an ingress.
*/}}
{{- define "reeve.matterBridge.backendUrl" -}}
{{- if .Values.adapters.matterBridge.backendUrl -}}
{{ .Values.adapters.matterBridge.backendUrl }}
{{- else -}}
http://{{ include "reeve.backend.serviceName" . }}.{{ .Release.Namespace }}.svc:{{ .Values.service.backend.port }}
{{- end -}}
{{- end }}

{{/*
Name of the Secret holding the matter-bridge's per-instance rwt_ workload gateway token.
Precedence: operator-supplied existing Secret (adapters.matterBridge.workloadTokenSecret) > chart-generated
<fullname>-matter-bridge-token (rendered by matter-bridge-token-secret.yaml with the lookup+randAlphaNum
generate-if-absent idiom, so the value is STABLE across upgrades).
*/}}
{{- define "reeve.matterBridge.tokenSecretName" -}}
{{- $s := include "reeve.matterBridge.tokenSource" . | fromYaml -}}
{{ include "reeve.secret.name" (dict "source" $s "fallback" (printf "%s-matter-bridge-token" (include "reeve.fullname" .))) }}
{{- end }}

{{/*
Secret key under which the raw rwt_ token is stored (default REEVE_WORKLOAD_TOKEN so the DaemonSet can
consume it directly via secretKeyRef, and the backend reads the same key). Override with
adapters.matterBridge.workloadTokenSecretKey when supplying an existing Secret with a different key.
*/}}
{{- define "reeve.matterBridge.tokenSecretKey" -}}
{{- $s := include "reeve.matterBridge.tokenSource" . | fromYaml -}}
{{ include "reeve.secret.key" (dict "source" $s "fallback" "REEVE_WORKLOAD_TOKEN") }}
{{- end }}

{{/*
Check if we need to create JWT signing key secret
*/}}
{{- define "reeve.createJwtSecret" -}}
{{- if and (not .Values.secrets.jwtSigningKey.existingSecret) .Values.secrets.jwtSigningKey.value }}
true
{{- else }}
false
{{- end }}
{{- end }}

{{/*
Check if we need to create bootstrap admin password secret
*/}}
{{- define "reeve.createBootstrapSecret" -}}
{{- if and (not .Values.secrets.bootstrapAdminPassword.existingSecret) .Values.secrets.bootstrapAdminPassword.value }}
true
{{- else }}
false
{{- end }}
{{- end }}

{{/*
Validate that required secrets are configured before rendering.
Fails helm template/install when secrets are missing or use placeholder values.

Banned placeholder strings (case-insensitive) for all secret fields:
  changeme, your-secret-here, your-jwt-signing-key,
  your-jwt-signing-key-min-32-chars, your-secure-password, placeholder,
  replace-me, todo, <changeme>, <placeholder>

For bootstrapAdminPassword, additionally banned:
  admin, admin123, admin123!, password, devpassword, devpassword123

Use existingSecret or externalSecret to supply secrets from a
Kubernetes Secret / external secret store without inline values.
*/}}
{{- define "reeve.validateSecrets" -}}
{{- range $id := list "kek" "kekPrevious" }}
{{- $source := index $.Values.dataProtection $id -}}
{{- if or $source.value $source.externalSecret }}
{{- fail (printf "SECURITY: dataProtection.%s value and externalSecret sources are not safe for the pre-upgrade migration Job; use an operator-created existingSecret, file, or ref." $id) }}
{{- end }}
{{- end }}
{{- if not (include "reeve.secret.mode" (dict "root" . "id" "oidc-state")) }}
{{- fail "SECURITY: configure exactly one of secrets.oidcStateSigningKey.value, existingSecret, externalSecret, file, or ref (at least 32 bytes, identical on every replica)." }}
{{- end }}


{{- $jwtSigningKey := .Values.secrets.jwtSigningKey.value | default "" | trim }}
{{- $jwtSigningKeyNormalized := $jwtSigningKey | lower }}
{{- $bootstrapPassword := .Values.secrets.bootstrapAdminPassword.value | default "" | trim }}
{{- $bootstrapPasswordNormalized := $bootstrapPassword | lower }}
{{- $databasePassword := .Values.database.password.value | default "" | trim }}
{{- $databasePasswordNormalized := $databasePassword | lower }}

{{- if not (or .Values.secrets.jwtSigningKey.existingSecret .Values.secrets.jwtSigningKey.externalSecret .Values.secrets.jwtSigningKey.file .Values.secrets.jwtSigningKey.ref) }}
{{- if not $jwtSigningKey }}{{- fail "SECURITY: configure exactly one of secrets.jwtSigningKey.value, existingSecret, externalSecret, or file." }}{{- end }}
{{- if or (eq $jwtSigningKeyNormalized "changeme") (eq $jwtSigningKeyNormalized "your-secret-here") (eq $jwtSigningKeyNormalized "your-jwt-signing-key") (eq $jwtSigningKeyNormalized "your-jwt-signing-key-min-32-chars") (eq $jwtSigningKeyNormalized "your-secure-password") (eq $jwtSigningKeyNormalized "placeholder") (eq $jwtSigningKeyNormalized "replace-me") (eq $jwtSigningKeyNormalized "todo") (eq $jwtSigningKeyNormalized "<changeme>") (eq $jwtSigningKeyNormalized "<placeholder>") }}
{{- fail "SECURITY: secrets.jwtSigningKey.value is set to a known placeholder value. Generate a real key with: openssl rand -base64 64" }}
{{- end }}
{{- end }}

{{- if not (or .Values.secrets.bootstrapAdminPassword.existingSecret .Values.secrets.bootstrapAdminPassword.externalSecret .Values.secrets.bootstrapAdminPassword.file .Values.secrets.bootstrapAdminPassword.ref) }}
{{- if not $bootstrapPassword }}{{- fail "SECURITY: configure exactly one of secrets.bootstrapAdminPassword.value, existingSecret, externalSecret, or file." }}{{- end }}
{{- if or (eq $bootstrapPasswordNormalized "changeme") (eq $bootstrapPasswordNormalized "admin") (eq $bootstrapPasswordNormalized "admin123") (eq $bootstrapPasswordNormalized "admin123!") (eq $bootstrapPasswordNormalized "password") (eq $bootstrapPasswordNormalized "devpassword") (eq $bootstrapPasswordNormalized "devpassword123") (eq $bootstrapPasswordNormalized "your-secret-here") (eq $bootstrapPasswordNormalized "your-secure-password") (eq $bootstrapPasswordNormalized "placeholder") (eq $bootstrapPasswordNormalized "replace-me") (eq $bootstrapPasswordNormalized "todo") (eq $bootstrapPasswordNormalized "<changeme>") (eq $bootstrapPasswordNormalized "<placeholder>") }}
{{- fail "SECURITY: secrets.bootstrapAdminPassword.value uses a known default/placeholder. Set a strong unique password." }}
{{- end }}
{{- end }}

{{- if and .Values.redis.external.existingSecret .Values.redis.external.password }}
{{- fail "redis.external.existingSecret and redis.external.password cannot both be set; choose one Redis password source." }}
{{- end }}
{{- if and (not .Values.redis.external.existingSecret) (ne .Values.redis.external.existingSecretPasswordKey "password") }}
{{- fail "redis.external.existingSecretPasswordKey requires redis.external.existingSecret." }}
{{- end }}

{{- if and (not .Values.postgresql.external.existingSecret) (not .Values.database.password.existingSecret) (not .Values.database.password.externalSecret) (not .Values.database.password.file) (not .Values.database.password.ref) }}
{{- if not $databasePassword }}
{{- fail "SECURITY: database.password is required when postgresql.external.existingSecret is not set. Use database.password.value, existingSecret, externalSecret, file or ref." }}
{{- end }}
{{- end }}
{{- if or (eq $databasePasswordNormalized "changeme") (eq $databasePasswordNormalized "your-secret-here") (eq $databasePasswordNormalized "your-secure-password") (eq $databasePasswordNormalized "placeholder") (eq $databasePasswordNormalized "replace-me") (eq $databasePasswordNormalized "todo") (eq $databasePasswordNormalized "<changeme>") (eq $databasePasswordNormalized "<placeholder>") }}
{{- fail "SECURITY: database.password.value is set to a known placeholder value. Set a strong password." }}
{{- end }}

{{- end }}

{{/*
The media plane's two invisible failures: an announced host MediaMTX cannot use, and a published port
that differs from the internal one. Both answer normally and then carry nothing.
*/}}
{{- define "reeve.mediaPlane.validate" -}}
{{- $plane := .Values.cameras.mediaPlane -}}
{{- $passwordSource := include "reeve.mediaPlane.passwordSource" . | fromYaml -}}
{{- range $field, $host := dict "publicHost" ($plane.publicHost | toString) "lanHost" ($plane.lanHost | toString) -}}
{{- if $host -}}
{{- if regexMatch "^[0-9a-fA-F:]+$" $host -}}
{{- /* A bare IPv6 address: colons are its syntax, not a port, and MediaMTX takes it as it is. */}}
{{- else if or (contains ":" $host) (contains "/" $host) (not (regexMatch "^[a-zA-Z0-9.-]+$" $host)) -}}
{{- fail (printf "cameras.mediaPlane.%s=%q must be a bare host — a name or an address, with no scheme, no port and no path. MediaMTX announces candidates on cameras.mediaPlane.mediaPort and cannot be told a different one; an entry it cannot resolve is skipped with a warning only its own log sees, so a viewer would get a candidate list that silently omits that address. Give the name or the address alone (for example cameras.example.org, or 192.0.2.10)." $field $host) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- if or (lt (int $plane.mediaPort) 1) (gt (int $plane.mediaPort) 65535) -}}
{{- fail (printf "cameras.mediaPlane.mediaPort=%v is not a port number." $plane.mediaPort) -}}
{{- end -}}
{{- $etp := $plane.externalTrafficPolicy | default "" | toString -}}
{{- if $etp -}}
{{- if not (has $etp (list "Cluster" "Local")) -}}
{{- fail (printf "cameras.mediaPlane.externalTrafficPolicy=%q must be Cluster or Local, spelled so, or left empty for the cluster's default. The API server refuses anything else only at apply, after the rest of the release has gone out." $etp) -}}
{{- end -}}
{{- if not (has ($plane.serviceType | toString) (list "LoadBalancer" "NodePort")) -}}
{{- fail (printf "cameras.mediaPlane.externalTrafficPolicy=%q is set on a %q media Service. The API server accepts the field only on LoadBalancer and NodePort, and refuses the Service otherwise. Leave it empty, or publish the plane as one of those two." $etp ($plane.serviceType | toString)) -}}
{{- end -}}
{{- end -}}
{{- range $name, $port := dict "signallingPort" $plane.signallingPort "controlPort" $plane.controlPort -}}
{{- if or (not (kindIs "int" (int $port))) (lt (int $port) 1) (gt (int $port) 65535) -}}
{{- fail (printf "cameras.mediaPlane.%s=%v is not a port number. It reaches both a containerPort and a listener address, so a value the API server accepts and the server does not is a pod that renders, applies and then exits." $name $port) -}}
{{- end -}}
{{- end -}}
{{- if or (eq (int $plane.mediaPort) (int $plane.controlPort)) (eq (int $plane.mediaPort) (int $plane.signallingPort)) -}}
{{- fail (printf "cameras.mediaPlane.mediaPort=%v collides with the signalling or control port. The media port is published to viewers; the other two are the backend's alone, and sharing a number would publish the control API that writes camera paths." $plane.mediaPort) -}}
{{- end -}}
{{- if eq (int $plane.signallingPort) (int $plane.controlPort) -}}
{{- fail (printf "cameras.mediaPlane.signallingPort and controlPort are both %v. They share one Service, so the same number twice is a duplicate port the API server rejects." $plane.signallingPort) -}}
{{- end -}}
{{- if not (or $passwordSource.value $passwordSource.existingSecret $passwordSource.externalSecret $passwordSource.file) -}}
{{- fail "SECURITY: cameras.mediaPlane.auth needs exactly one password source: cameras.mediaPlane.auth.passwordSource.value, existingSecret, externalSecret or file." -}}
{{- end -}}
{{- /* MediaMTX's own allowlist for a credential, transcribed from conf/credential.go on the pinned
       version rather than from its error message, which names characters it does not accept. Both
       fields go through it, and a value it refuses exits the process at startup. */}}
{{- $credential := `^[a-zA-Z0-9!\$\(\)\*\+\.;<=>\[\]\^_\-\{\}@#&]+$` -}}
{{- if not (regexMatch $credential ($plane.auth.username | toString)) -}}
{{- fail "cameras.mediaPlane.auth.username holds a character MediaMTX will not accept in a credential. It takes letters, digits and ! $ ( ) * + . ; < = > [ ] ^ _ - { } @ # & and nothing else; anything outside that either fails its validator or breaks the parse of the environment variable it arrives in, and either way the server exits at startup rather than refusing a login. Leave it as the default `reeve` unless there is a reason not to." -}}
{{- end -}}
{{- /* Only when this chart is the one that renders it. With an existingSecret the inline value reaches
       nothing, and failing the render over a leftover would block the migration INTO a Secret. */}}
{{- if $passwordSource.value -}}
{{- /* YAML would read an unquoted 12345678 as a number and hand on "1.2345678e+07". The chart and the
       plane agree on that, so nothing breaks — the operator's password is simply not what they typed. */}}
{{- if not (kindIs "string" $passwordSource.value) -}}
{{- fail (printf "cameras.mediaPlane.auth.passwordSource.value was read as a %s, not a string. Quote it, or use --set-string." (kindOf $passwordSource.value)) -}}
{{- end -}}
{{- if not (regexMatch $credential ($passwordSource.value | toString)) -}}
{{- fail "cameras.mediaPlane.auth.password holds a character MediaMTX will not accept in a credential. It takes letters, digits and ! $ ( ) * + . ; < = > [ ] ^ _ - { } @ # & and nothing else. Everything outside that — space, a quote, a backslash, % ' , / : ? ` | ~ — either fails its validator or breaks the parse of the environment variable the value arrives in, and the server exits at startup with only its own log to say why. A backslash is worse still: one that forms a valid JSON escape decodes to a DIFFERENT password, so the plane starts happily and then refuses the backend every time, with nothing anywhere saying so. Generate one with: openssl rand -base64 32 | tr '+/' '-_'. A password handed over through cameras.mediaPlane.auth.existingSecret obeys the same rule and is the one case nothing here can check." -}}
{{- end -}}
{{- end -}}
{{- /* A duration in whole seconds, and enough of them. The default this exists to forbid can be
       written 2s or 2000ms, a shorter one is worse than the default, and a value the server cannot
       parse at all crash-loops the pod — so the accepted shape is narrow on purpose. */}}
{{- $gather := $plane.trackGatherTimeout | toString -}}
{{- if not (regexMatch "^[0-9]+s$" $gather) -}}
{{- fail (printf "cameras.mediaPlane.trackGatherTimeout=%q must be whole seconds written like \"20s\". MediaMTX parses its own duration syntax and exits on one it cannot read, so a typo here is a crash-looping pod rather than a warning; a bare number is not a duration at all." $gather) -}}
{{- end -}}
{{- if lt (int (trimSuffix "s" $gather)) 10 -}}
{{- fail (printf "cameras.mediaPlane.trackGatherTimeout=%q is below the 10s floor this chart enforces; MediaMTX's own default is 2s, which a camera that must allocate an encoder before it sends anything does not meet: the session is closed and no path appears. This budget belongs to the PUBLISHER and is not in a viewer's window — a viewer waiting on a cold path is cut loose by readTimeout instead, measured. It is a GLOBAL setting, so raising it later restarts the WebRTC server and terminates every live session — set it now, to 20s or more." $gather) -}}
{{- end -}}
{{- /* Both lists take stun:<host or IP>[:<port>] and nothing else, so no credential or option can ride
       along to MediaMTX or a browser. */}}
{{- range $field := list "stunUrls" "viewerStunUrls" -}}
{{- $entries := index $plane $field | default list -}}
{{- if not (kindIs "slice" $entries) -}}
{{- fail (printf "cameras.mediaPlane.%s was read as a %s, not a list of strings. Write it as a YAML list, for example [\"stun:192.0.2.1:3478\"]." $field (kindOf $entries)) -}}
{{- end -}}
{{- range $i, $entry := $entries -}}
{{- if not (and (kindIs "string" $entry) (regexMatch "^stun:(\\[[0-9a-fA-F:.]+\\]|[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?)(:[0-9]{1,5})?$" $entry)) -}}
{{- fail (printf "cameras.mediaPlane.%s[%d] must be a stun: URL of the form stun:<host or IP>[:<port>], such as \"stun:192.0.2.1:3478\" or \"stun:[2001:db8::1]:3478\". Nothing else is accepted: no // after the scheme, no user information, path or query, and no turn: or stuns: entry, so a credential never reaches MediaMTX or a browser through this list." $field $i) -}}
{{- end -}}
{{- $port := regexFind ":[0-9]{1,5}$" (trimPrefix "stun:" $entry) | trimPrefix ":" -}}
{{- if and $port (or (lt (atoi $port) 1) (gt (atoi $port) 65535)) -}}
{{- fail (printf "cameras.mediaPlane.%s[%d] has port %s; a port must be 1 to 65535. The backend drops such an entry from the browser's list." $field $i $port) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- /* The warm retry (8s) must hold the gather, a warm WHEP answer (0.1s) and ICE (about 1s); 6s is the
       largest whole-second timeout that leaves room for the last two. */}}
{{- $stunGather := $plane.stunGatherTimeout | toString -}}
{{- if not (regexMatch "^[1-9][0-9]*s$" $stunGather) -}}
{{- fail (printf "cameras.mediaPlane.stunGatherTimeout=%q must be whole seconds written like \"2s\", at least one. MediaMTX parses its own duration syntax and exits on one it cannot read, so a typo here is a crash-looping pod rather than a warning." $stunGather) -}}
{{- end -}}
{{- if gt (int (trimSuffix "s" $stunGather)) 6 -}}
{{- fail (printf "cameras.mediaPlane.stunGatherTimeout=%q is above the 6s this chart allows. The viewer's warm retry has an 8s deadline and must hold the gather, a warm WHEP answer (about 0.1s) and ICE (about 1s), and the backend gives up on the plane's answer after 12s. A longer wait turns a dead STUN server into failed sessions instead of a missing address." $stunGather) -}}
{{- end -}}
{{- end -}}

{{/*
The browser's STUN list: viewerStunUrls and nothing else. It never inherits the plane's stunUrls, which
would turn on viewer STUN and candidate trickle for an operator who only meant the plane.
*/}}
{{- define "reeve.mediaPlane.viewerStunUrls" -}}
{{- $plane := .Values.cameras.mediaPlane -}}
{{- toJson ($plane.viewerStunUrls | default list) -}}
{{- end -}}

{{/*
Where the plane's password comes from: the operator's own Secret, or the one this chart renders from
cameras.mediaPlane.auth.password. Both the plane and the backend read the same key.
*/}}
{{/*
Guards the second ingest shape: a route that negotiates with a camera for whoever asks, and a
deadline the plane will not wait past.
*/}}
{{- define "reeve.mediaPlane.validateIngest" -}}
{{- $plane := .Values.cameras.mediaPlane -}}
{{- $read := $plane.readTimeout | toString -}}
{{- if not (regexMatch "^[1-9][0-9]*s$" $read) -}}
{{- fail (printf "cameras.mediaPlane.readTimeout=%q must be whole seconds written like \"10s\", with no leading zero. MediaMTX parses its own duration syntax and exits on one it cannot read; a leading zero is worse than a typo, because this chart's own template arithmetic would read it as octal and hand the backend a different number from the one the server uses." $read) -}}
{{- end -}}
{{- /* Both bounds apply to every plane camera and not only to an ingested one: the backend's WHEP
       wait is rendered from this value too, so it is out here rather than under ingest.enabled. */}}
{{- if lt (atoi (trimSuffix "s" $read)) 10 -}}
{{- fail (printf "cameras.mediaPlane.readTimeout=%q is below the ten seconds the plane's client gives an endpoint it pulls from. It is what the backend's own two deadlines are derived from — its ingest budget is this less two and its wait for the plane's verdict is this plus two — so lowering it cuts a camera that was answering." $read) -}}
{{- end -}}
{{- if gt (atoi (trimSuffix "s" $read)) 16 -}}
{{- fail (printf "cameras.mediaPlane.readTimeout=%q is above the sixteen seconds this ladder has room for. Everything on this path is nested inside ONE viewer's click: the browser gives the whole negotiation twenty seconds, the backend waits readTimeout+2 for the plane's verdict, and the plane's pull is what this bounds. Above 16s the backend is still waiting after the browser has given up, and the plane's path is on-demand — measured, it is dialled once per reader arrival and dropped when that reader goes, so nothing warms up behind the failure either. A camera that cannot answer inside this window cannot be served by an on-demand path at all, and raising this does not change that." $read) -}}
{{- end -}}
{{- if $plane.ingest.enabled -}}
{{- $ingestSource := include "reeve.mediaPlane.ingestSource" . | fromYaml -}}
{{- if not (or $ingestSource.value $ingestSource.existingSecret $ingestSource.externalSecret $ingestSource.file) -}}
{{- fail "SECURITY: cameras.mediaPlane.ingest needs exactly one secretSource: value, existingSecret, externalSecret or file." -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
The plane's own read timeout, as the backend has to know it: both of the backend's deadlines are one
step either side of this, and it does that arithmetic itself so the ladder lives in one place.
Rendered as a .NET TimeSpan — a bare number binds as DAYS.
*/}}
{{- define "reeve.mediaPlane.readTimeout" -}}
{{- $read := atoi (trimSuffix "s" (.Values.cameras.mediaPlane.readTimeout | toString)) -}}
{{- printf "00:%02d:%02d" (div $read 60) (mod $read 60) -}}
{{- end -}}

{{- define "reeve.mediaPlane.passwordRef" -}}
{{- $s := include "reeve.mediaPlane.passwordSource" . | fromYaml -}}
name: {{ include "reeve.secret.name" (dict "source" $s "fallback" (printf "%s-media-plane-password" (include "reeve.fullname" .))) }}
key: {{ include "reeve.secret.key" (dict "source" $s "fallback" "password") }}
{{- end -}}

{{/*
Where the ingest secret comes from: the operator's own Secret, or the one this chart renders from
cameras.mediaPlane.ingest.secret. Only the backend reads it — the plane is handed a credential
derived from it, per camera, inside the address it was told to pull.
*/}}
{{- define "reeve.mediaPlane.ingestSecretRef" -}}
{{- $s := include "reeve.mediaPlane.ingestSource" . | fromYaml -}}
name: {{ include "reeve.secret.name" (dict "source" $s "fallback" (printf "%s-media-plane-ingest" (include "reeve.fullname" .))) }}
key: {{ include "reeve.secret.key" (dict "source" $s "fallback" "ingest-secret") }}
{{- end -}}

{{/*
Hardware encoding, validated. Two halves that a cluster can satisfy independently: something has to
pass the device in, and the encoder has to be told it is there. Either alone renders a pod that starts
and encodes nothing, so neither alone is allowed to render at all.

MEASURED on this chart's own pod shape, one variable at a time, on the pinned stock image:
  an extended resource requested, no mount   -> open() OK, h264_vaapi rc=0
  hostPath + right render GID, unprivileged  -> open() EPERM, "No VA display found"
  hostPath + right render GID, privileged    -> open() OK, h264_vaapi rc=0
A bind-mounted char device is visible and unopenable: the runtime's device cgroup denies it and the
file mode never gets a say. Requesting a resource is the other way in, and the one that costs nothing.
*/}}
{{- define "reeve.mediaPlane.validateGpu" -}}
{{- $remux := .Values.cameras.mediaPlane.remux -}}
{{- /* Defaulted, not assumed: a values file that nulls a sub-map must reach a refusal that names the
       value it wants, rather than dying on a nil pointer that names nothing. */}}
{{- $gpu := default (dict) $remux.gpu -}}
{{- $hostPath := default (dict) $gpu.hostPath -}}
{{- if and (get $hostPath "enabled") (not $gpu.enabled) -}}
{{- fail "cameras.mediaPlane.remux.gpu.hostPath.enabled without gpu.enabled: the device would be mounted for an encoder never told it is there, and every re-encode would still ask for software." -}}
{{- end -}}
{{- if $gpu.enabled -}}
{{- if not $gpu.encoder -}}
{{- fail "cameras.mediaPlane.remux.gpu.encoder is required when gpu.enabled: it is what go2rtc is asked for as #hardware=<encoder>. `vaapi` covers Intel and AMD; any other value needs its own entry in gpu.ffmpeg." -}}
{{- end -}}
{{- if and (not $gpu.ffmpeg) (ne (toString $gpu.encoder) "vaapi") -}}
{{- fail (printf "cameras.mediaPlane.remux.gpu.encoder is %q, so gpu.ffmpeg must name its go2rtc entry: the chart can only seed one for vaapi. MEASURED for vaapi: go2rtc's built-in #hardware template inserts hwupload with no device reference and ffmpeg refuses, so an encoder with no entry naming a device fails at dial rather than at render." $gpu.encoder) -}}
{{- end -}}
{{- /* Something has to actually pass the device. hostPath is one way; an extended resource is the
       other, and it is a resource exactly because it is neither cpu, memory nor a standard kind. */}}
{{- $limits := default (dict) (default (dict) ($remux.resources | default .Values.resources.adapters)).limits -}}
{{- $extended := false -}}
{{- range $name, $_ := $limits -}}
{{- if not (or (has $name (list "cpu" "memory" "ephemeral-storage")) (hasPrefix "hugepages-" $name)) -}}
{{- $extended = true -}}
{{- end -}}
{{- end -}}
{{- if not (or (get $hostPath "enabled") $extended) -}}
{{- fail "cameras.mediaPlane.remux.gpu.enabled with nothing to pass a device: set gpu.hostPath.enabled to bind-mount one off the node, or request your device plugin's resource in cameras.mediaPlane.remux.resources.limits (e.g. gpu.intel.com/i915: 1). Without either the encoder is told a card is there and every re-encode dials a device that is not." -}}
{{- end -}}
{{- end -}}
{{- if get $hostPath "enabled" -}}
{{- if not (get $hostPath "privileged") -}}
{{- fail "cameras.mediaPlane.remux.gpu.hostPath needs privileged: true. MEASURED: the runtime's device cgroup denies a bind-mounted char device, so an unprivileged pod holds a /dev node it cannot open -- ffmpeg answers `No VA display found`, indistinguishable from having been passed nothing. Privilege also grants the whole host /dev and every capability, so prefer a device plugin's resource where one is available." -}}
{{- end -}}
{{- if not (gt (int (get $hostPath "renderGroupId")) 0) -}}
{{- fail "cameras.mediaPlane.remux.gpu.hostPath.renderGroupId is required: read it on the node with `stat -c %g /dev/dri/renderD128`. The pod runs as a non-root user and the render node is mode 660, so without the group it opens no device and fails exactly as if none were passed." -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
MediaMTX's whole configuration. A named template so the Deployment can checksum exactly what the
ConfigMap holds; including the file that carries the annotation would recurse.
*/}}
{{- /* SEED only — the pod copies this into a writable volume at start. go2rtc persists every stream
       the backend registers back into the file it loaded, so a ConfigMap mounted straight in answers
       400 to a registration it has already performed, which reads exactly like a failure.
       There is deliberately no `streams` key: seeding one as an empty flow mapping breaks go2rtc's own
       YAML writer, and every write then fails with `did not find expected key`. Both measured. */}}
{{- define "reeve.mediaPlane.remuxConfig" -}}
{{- $remux := .Values.cameras.mediaPlane.remux -}}
api:
  listen: ":{{ $remux.apiPort }}"
{{- /* Its own RTSP leg, on LOOPBACK. A transcoding source publishes back through it, so without one
       every such source is refused; bound to 127.0.0.1 it is reachable from this pod and nowhere else,
       and no Service publishes it. WebRTC and HLS stay off — those would be the second way in. */}}
rtsp:
  listen: "127.0.0.1:{{ $remux.rtspPort }}"
webrtc:
  listen: ""
srtp:
  listen: ""
hls:
  listen: ""
{{- if $remux.gpu.enabled }}
{{- /* MEASURED: go2rtc's own #hardware flags insert hwupload with no device reference and ffmpeg
       refuses. Naming the device here is what makes the bound card usable. The operator's own
       entries replace this outright, which is how any encoder but vaapi is reached. */}}
{{- $entries := $remux.gpu.ffmpeg }}
{{- if not $entries }}
{{- $entries = dict "h264/vaapi" (printf "-init_hw_device vaapi=va:%s -filter_hw_device va -c:v h264_vaapi -g 50 -bf 0" $remux.gpu.devicePath) }}
{{- end }}
ffmpeg:
{{- toYaml $entries | nindent 2 }}
{{- end }}
{{- end -}}

{{- define "reeve.mediaPlane.config" -}}
{{- $plane := .Values.cameras.mediaPlane -}}
logLevel: {{ $plane.logLevel | quote }}
logDestinations: [stdout]
{{- /* Global, so it lengthens every read. It does NOT bound a WHEP source handshake on its own:
       measured, the server cut one at ten seconds flat while this said sixteen. */}}
readTimeout: {{ $plane.readTimeout | quote }}
{{- /* What actually bounds the plane's pull, and the reason the line above was not enough. Rendered
       from the same value so the ladder really is one number rather than two that drift. */}}
webrtcHandshakeTimeout: {{ $plane.readTimeout | quote }}
api: yes
apiAddress: :{{ $plane.controlPort }}
{{- if $plane.remux.enabled }}
{{- /* The fMP4 rung's only reader is the remux, one hop away on a ClusterIP. RTSP is what it reads a
       plane path over, and it is off entirely when nothing would read it. */}}
rtsp: yes
{{- /* Loopback: the only reader shares this pod's network namespace, and the account RTSP
       authenticates is the one standing in front of every camera the plane holds. */}}
rtspAddress: 127.0.0.1:{{ $plane.rtspPort }}
{{- /* TCP alone: the UDP transport wants a published port range beside the muxed media port, and the
       one reader is inside the cluster. Measured on the pinned image — an unknown key here is not a
       warning, the server exits on it. */}}
rtspTransports: [tcp]
{{- else }}
rtsp: no
{{- end }}
rtmp: no
hls: no
srt: no
moq: no
playback: no
metrics: no
webrtc: yes
webrtcAddress: :{{ $plane.signallingPort }}
webrtcLocalUDPAddress: :{{ $plane.mediaPort }}
webrtcLocalTCPAddress: :{{ $plane.mediaPort }}
webrtcIPsFromInterfaces: yes
{{- $announced := list -}}
{{- if $plane.lanHost }}{{- $announced = append $announced $plane.lanHost -}}{{- end -}}
{{- if $plane.publicHost }}{{- $announced = append $announced $plane.publicHost -}}{{- end }}
{{- if $announced }}
{{- /* Both, when both are set: MediaMTX gathers a candidate per host, and a viewer picks whichever
       one it can actually reach rather than being told to choose. */}}
webrtcAdditionalHosts: [{{ range $i, $h := $announced }}{{ if $i }}, {{ end }}{{ $h | quote }}{{ end }}]
{{- end }}
webrtcTrackGatherTimeout: {{ $plane.trackGatherTimeout | quote }}
{{- if $plane.stunUrls }}
{{- /* Gathering waits for every entry, bounded by the timeout; an IP literal spares the plane pod's DNS,
       which that timeout does not bound. Start-time like every WebRTC key. */}}
webrtcICEServers2:
  {{- range $plane.stunUrls }}
  - url: {{ . | quote }}
  {{- end }}
webrtcSTUNGatherTimeout: {{ $plane.stunGatherTimeout | quote }}
{{- end }}
{{- /* One account, and the password is NOT here: MTX_AUTHINTERNALUSERS_0_PASS overrides this file from
       the Deployment's env, so the ConfigMap never carries it. `ips` narrows the same account further
       where an operator knows the backend's pod CIDR; on its own it would be the only control, and an
       empty list means any address. */}}
authInternalUsers:
  - user: {{ $plane.auth.username | quote }}
    pass: replaced-from-the-environment
    ips: [{{ range $i, $c := $plane.controlAllowedCidrs }}{{ if $i }}, {{ end }}{{ $c | quote }}{{ end }}]
    permissions: [{action: publish}, {action: read}, {action: api}]
  {{- if $plane.remux.enabled }}
  {{- /* The remux, which shares this pod's network namespace. Anonymous and READ-only and loopback-only:
         go2rtc answers `GET /api/streams` with each source URL verbatim to whoever can reach its API, so
         a credential given to it is a credential handed back. Measured with controls — an anonymous read
         from loopback returns the track, an anonymous publish is 401, the anonymous API is 401. */}}
  - user: any
    ips: [127.0.0.1/32]
    permissions: [{action: read}]
  {{- end }}
{{- /* How long a viewer is held on an on-demand path while its source starts; its default is ten seconds
       whatever readTimeout says. Rendered from the same value, so it applies to every path. */}}
pathDefaults:
  sourceOnDemandStartTimeout: {{ $plane.readTimeout | quote }}
paths: {}
{{- end -}}

{{- define "reeve.managed.mountNeeded" -}}
{{- if or .Values.managed.existingConfigMap .Values.managed.files }}true{{- end }}
{{- end }}

{{- define "reeve.managed.directory" -}}
{{- if .Values.managed.directory }}{{ .Values.managed.directory }}{{- else if include "reeve.managed.mountNeeded" . }}/etc/reeve/managed{{- end }}
{{- end }}

{{- define "reeve.managed.configMapName" -}}
{{- if .Values.managed.existingConfigMap }}{{ .Values.managed.existingConfigMap }}{{- else }}{{ include "reeve.fullname" . }}-managed{{- end }}
{{- end }}

{{- define "reeve.managed.validate" -}}
{{- if and .Values.managed.existingConfigMap .Values.managed.files }}
{{- fail "managed.existingConfigMap and managed.files are alternatives; set one." }}
{{- end }}
{{- range $name, $_ := .Values.managed.files }}
{{- if not (hasSuffix ".json" $name) }}
{{- fail (printf "managed.files key %q must end in .json; only *.json files are read." $name) }}
{{- end }}
{{- end }}
{{- end }}

{{/*
The port of the proxy the backend offers extra plugin pools, a whole number of 1-65535. Read only when pools is set.
*/}}
{{- define "reeve.pools.egressPort" -}}
{{- include "reeve.wholeNumber" (dict "key" "backend.poolEgressProxy.port" "value" .Values.backend.poolEgressProxy.port "min" 1 "max" 65535 "authority" "a port has") -}}
{{- end }}

{{/*
The name of the Deployment of one extra plugin pool. Input: dict "root" $ "id" <pool id>.
*/}}
{{- define "reeve.pools.name" -}}
{{ include "reeve.fullname" .root }}-pool-{{ .id }}
{{- end }}

{{/*
The Secret that holds the token of one extra plugin pool. Input: dict "root" $ "pool" <pool entry>.
The pool's Deployment hashes this manifest, so a new token restarts that pool alone.
*/}}
{{- define "reeve.pools.tokenSecret" -}}
apiVersion: v1
kind: Secret
metadata:
  name: {{ include "reeve.pools.name" (dict "root" .root "id" .pool.id) }}-token
  labels:
    {{- include "reeve.labels" .root | nindent 4 }}
    app.kubernetes.io/component: plugin-pool
    reeve-iot.dev/pool-id: {{ .pool.id | quote }}
  {{- if .root.Values.argocd.enabled }}
  annotations:
    "argocd.argoproj.io/sync-wave": "-5"
  {{- end }}
type: Opaque
stringData:
  token: {{ .pool.token | quote }}
{{- end }}

{{/*
Refuses the proxy port of the backend's own HTTP port. Read when pools is set or the default pool is a sidecar.
*/}}
{{- define "reeve.pools.validateEgressPort" -}}
{{- if eq (include "reeve.pools.egressPort" . | int) 8080 -}}
{{- fail "backend.poolEgressProxy.port must not be 8080: that is the backend's own HTTP port, and the proxy could not listen on it. Choose another port, such as 1080." -}}
{{- end -}}
{{- end }}

{{/*
Refuses what the chart cannot render safely for pools. No message holds a token, and a message names an id only when
the id has the shape of a pool id.
*/}}
{{- define "reeve.pools.validate" -}}
{{- if .Values.pools -}}
{{- if not (kindIs "slice" .Values.pools) -}}
{{- fail "pools must be a list of entries, each with an id and either token or existingSecret." -}}
{{- end -}}
{{- if include "reeve.backend.clustered" . -}}
{{- fail "pools cannot be combined with a clustered backend (coordination.clustered=true, or replicaCount above 1 while coordination.clustered is unset): a clustered backend refuses every extra pool at boot. Run one replica, or remove pools." -}}
{{- end -}}
{{- $ids := dict -}}
{{- range $i, $pool := .Values.pools -}}
{{- if not (kindIs "map" $pool) -}}
{{- fail (printf "pools[%d] must be a map with an id and either token or existingSecret." $i) -}}
{{- end -}}
{{- if not (and (kindIs "string" $pool.id) (regexMatch "^[a-z0-9-]{1,63}$" $pool.id)) -}}
{{- fail (printf "pools[%d].id must be a quoted string of 1 to 63 characters of lowercase letters, digits and hyphens: the id of a pool created in the panel." $i) -}}
{{- end -}}
{{- if not (regexMatch "^[a-z0-9]([a-z0-9-]*[a-z0-9])?$" $pool.id) -}}
{{- fail (printf "pools[%d].id must begin and end with a letter or digit: the chart makes the Kubernetes name of the pool from it. Use an id of the pool that begins and ends with a letter or digit, or run that pool without the chart." $i) -}}
{{- end -}}
{{- if gt (len (include "reeve.pools.name" (dict "root" $ "id" $pool.id))) 63 -}}
{{- fail (printf "pools[%d].id makes a Kubernetes name of more than 63 characters with the release's name. Use a shorter id of the pool or a shorter fullnameOverride." $i) -}}
{{- end -}}
{{- if eq $pool.id "default" -}}
{{- fail (printf "pools[%d].id must not be \"default\": that id is the default pool, which runs as a sidecar of the backend pod or as a child of the backend (defaultPool.mode). Use the id of a pool created in the panel." $i) -}}
{{- end -}}
{{- if hasKey $ids $pool.id -}}
{{- fail (printf "pools[%d].id %q is listed twice. Every pool has one entry." $i $pool.id) -}}
{{- end -}}
{{- $_ := set $ids $pool.id true -}}
{{- $hasToken := not (empty $pool.token) -}}
{{- $hasExisting := not (empty $pool.existingSecret) -}}
{{- if eq $hasToken $hasExisting -}}
{{- fail (printf "pools entry %q must set exactly one of token and existingSecret, not both and not neither." $pool.id) -}}
{{- end -}}
{{- if $hasToken -}}
{{- if not (kindIs "string" $pool.token) -}}
{{- fail (printf "pools entry %q: token must be a string." $pool.id) -}}
{{- end -}}
{{- end -}}
{{- if $hasExisting -}}
{{- if not (and (kindIs "map" $pool.existingSecret) (kindIs "string" $pool.existingSecret.name) $pool.existingSecret.name (kindIs "string" $pool.existingSecret.key) $pool.existingSecret.key) -}}
{{- fail (printf "pools entry %q: existingSecret must be a map with the name of the Secret and the key that holds the token." $pool.id) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- $_ := include "reeve.pools.validateEgressPort" . -}}
{{- $port := include "reeve.pools.egressPort" . | int -}}
{{- if eq $port (int .Values.service.backend.port) -}}
{{- fail (printf "backend.poolEgressProxy.port must not equal service.backend.port (%d): the backend Service would carry two ports with one number. Choose another port, such as 1080." $port) -}}
{{- end -}}
{{- end -}}
{{- end }}

{{/*
One container that runs the plugin host program as a pool that connects, in the image of the backend.
Input: dict "root" $ "name" <container name> "id" <pool id> "url" <backend URL> "command" <list of words>
"resources" <resources map> "tokenVolume" "filesVolume" "tmpVolume" <volume names>, and "ready" true to
mark the pool ready while its session is accepted and to probe that mark. Optional: "script" in place of "command"
(a shell script run as /bin/sh -c), "restartPolicy" (Always makes the container a native sidecar), "extraEnv" (a
list of environment entries rendered after the pool's own).
*/}}
{{- define "reeve.pool.container" -}}
{{- $words := list }}
{{- range .command }}
{{- $words = append $words (quote .) }}
{{- end -}}
- name: {{ .name }}
  {{- with .restartPolicy }}
  restartPolicy: {{ . }}
  {{- end }}
  {{- /* Exactly the backend's image and tag: the handshake refuses any other build. */}}
  image: {{ include "reeve.image" (merge (dict "defaultTag" .root.Chart.AppVersion) .root.Values.image.backend) | quote }}
  imagePullPolicy: {{ .root.Values.image.backend.pullPolicy }}
  {{- /* The image starts the backend by default; the pool is the plugin host program. */}}
  {{- if .script }}
  command:
    - /bin/sh
    - -c
    - |
      {{- .script | nindent 6 }}
  {{- else }}
  command: [{{ join ", " $words }}]
  {{- end }}
  {{- with .root.Values.securityContext }}
  securityContext:
    {{- toYaml . | nindent 4 }}
  {{- end }}
  env:
    - name: REEVE_POOL_ID
      value: {{ .id | quote }}
    - name: REEVE_POOL_URL
      value: {{ .url | quote }}
    - name: REEVE_POOL_TOKEN_FILE
      value: /run/reeve-secrets/pool/token
    - name: REEVE_POOL_FILES_DIR
      value: /var/lib/reeve
    {{- if .ready }}
    - name: REEVE_POOL_READY_FILE
      value: /tmp/reeve-pool-ready
    {{- end }}
    {{- with .extraEnv }}
    {{- toYaml . | nindent 4 }}
    {{- end }}
  {{- if .ready }}
  readinessProbe:
    exec:
      command:
        - /bin/sh
        - -c
        - '[ -f "$REEVE_POOL_READY_FILE" ]'
    failureThreshold: 1
  {{- end }}
  volumeMounts:
    - name: {{ .tokenVolume }}
      mountPath: /run/reeve-secrets/pool
      readOnly: true
    - name: {{ .filesVolume }}
      mountPath: /var/lib/reeve
    - name: {{ .tmpVolume }}
      mountPath: /tmp
  resources:
    {{- toYaml .resources | nindent 4 }}
{{- end }}

{{/*
The volumes of a pool container: its token from a Secret, the plugin files it fetches and its temporary files.
Input: dict "tokenVolume" "filesVolume" "tmpVolume" <volume names> "secretName" <Secret> "secretKey" <key in it>.
*/}}
{{- define "reeve.pool.volumes" -}}
- name: {{ .tokenVolume }}
  secret:
    secretName: {{ .secretName }}
    items:
      - key: {{ .secretKey }}
        path: token
{{- /* Where the pool keeps the plugin files it fetches from the backend. */}}
- name: {{ .filesVolume }}
  emptyDir: {}
{{- /* Temporary files. */}}
- name: {{ .tmpVolume }}
  emptyDir:
    sizeLimit: 1Gi
{{- end }}

{{/*
Where the default pool runs: "sidecar" (a container of the backend pod) or "child" (the backend launches it). Empty
defaultPool.mode means sidecar, or child when the backend is clustered, which refuses a default pool it does not launch.
*/}}
{{- define "reeve.defaultPool.mode" -}}
{{- $mode := .Values.defaultPool.mode | default "" | toString -}}
{{- if not (has $mode (list "" "sidecar" "child")) -}}
{{- fail (printf "defaultPool.mode=%q is invalid. Must be one of: sidecar, child, or empty." $mode) -}}
{{- end -}}
{{- $clustered := not (empty (include "reeve.backend.clustered" .)) -}}
{{- if and (eq $mode "sidecar") $clustered -}}
{{- fail "defaultPool.mode=sidecar cannot be combined with a clustered backend (coordination.clustered=true, or replicaCount above 1 while coordination.clustered is unset): a clustered host launches its own default pool on every replica. Set defaultPool.mode to child or leave it empty, or run one replica." -}}
{{- end -}}
{{- if $mode -}}{{ $mode }}{{- else if $clustered -}}child{{- else -}}sidecar{{- end -}}
{{- end }}

{{- /*
The token the backend and the sidecar share. With no tokenSource the chart generates one once, keeps it in the
<fullname>-default-pool-token Secret and reads it back on upgrade, memoised on .Values so every template in one render
sees the same token. Under ArgoCD lookup returns nothing and a new token would be minted on every sync, so the chart
refuses and asks for a tokenSource instead.
*/ -}}
{{- define "reeve.defaultPool.tokenSource" -}}
{{- $source := .Values.defaultPool.tokenSource | default dict -}}
{{- if or $source.file $source.ref -}}
{{- fail "defaultPool.tokenSource does not support file or ref: the sidecar reads its token from a Secret the chart mounts, and it has no provider for a ref and no access to the backend's hostSecretMounts. Use value, existingSecret or externalSecret, or set defaultPool.mode=child." -}}
{{- end -}}
{{- if or $source.value $source.existingSecret $source.externalSecret -}}
{{ toYaml $source }}
{{- else -}}
{{ toYaml (dict "value" (include "reeve.defaultPool.generatedToken" .)) }}
{{- end -}}
{{- end -}}

{{- define "reeve.defaultPool.generatedToken" -}}
{{- if not (hasKey .Values.defaultPool "generatedToken") -}}
{{- if .Values.argocd.enabled -}}
{{- fail "defaultPool.mode resolves to sidecar with argocd.enabled=true and no defaultPool.tokenSource.\nThe backend and the sidecar share a token, and the chart cannot keep a generated one: under ArgoCD `lookup` returns nothing, so a new token would be minted on every sync.\nSet defaultPool.tokenSource to value, existingSecret or externalSecret (a token is rpt_ followed by 43 characters of letters, digits, hyphen and underscore), or set defaultPool.mode=child." -}}
{{- end -}}
{{- $existing := lookup "v1" "Secret" .Release.Namespace (include "reeve.defaultPool.generatedSecretName" .) -}}
{{- $token := "" -}}
{{- if and $existing $existing.data (index $existing.data "token") -}}
{{- $token = index $existing.data "token" | b64dec -}}
{{- else -}}
{{- $token = printf "rpt_%s" (randAlphaNum 43) -}}
{{- end -}}
{{- $_ := set .Values.defaultPool "generatedToken" $token -}}
{{- end -}}
{{- .Values.defaultPool.generatedToken -}}
{{- end -}}

{{- define "reeve.defaultPool.generatedSecretName" -}}
{{ include "reeve.fullname" . }}-default-pool-token
{{- end -}}

{{- define "reeve.defaultPool.tokenSecretName" -}}
{{ include "reeve.secret.name" (dict "root" . "source" (include "reeve.defaultPool.tokenSource" . | fromYaml) "fallback" (include "reeve.defaultPool.generatedSecretName" .) "existingName" "") }}
{{- end -}}

{{- define "reeve.defaultPool.tokenSecretKey" -}}
{{ include "reeve.secret.key" (dict "source" (include "reeve.defaultPool.tokenSource" . | fromYaml) "fallback" "token") }}
{{- end -}}

{{- define "reeve.defaultPool.backendTokenDirectory" -}}
/run/reeve-secrets/default-pool
{{- end -}}

{{- define "reeve.defaultPool.backendTokenFile" -}}
{{ include "reeve.defaultPool.backendTokenDirectory" . }}/token
{{- end -}}

{{/*
Refuses what the chart cannot render safely for the default pool: a proxy port that is the backend's own, and a
backend.extraEnv entry that sets what the chart sets for the sidecar and so would give the backend a token or proxy
address the sidecar does not have.
*/}}
{{- define "reeve.defaultPool.validate" -}}
{{- if eq (include "reeve.defaultPool.mode" .) "sidecar" -}}
{{- $_ := include "reeve.defaultPool.tokenSource" . -}}
{{- $_ := include "reeve.pools.validateEgressPort" . -}}
{{- range $i, $entry := .Values.backend.extraEnv -}}
{{- $name := toString (default "" $entry.name) -}}
{{- if or (hasPrefix "plugins__pools__default__" (lower $name)) (hasPrefix "plugins__pools__egressproxy__" (lower $name)) -}}
{{- fail (printf "backend.extraEnv[%d] sets %s, which the chart sets itself while the default pool runs as a sidecar: the backend would read a token or a proxy address the sidecar does not have. Remove it and use defaultPool and backend.poolEgressProxy, or set defaultPool.mode=child." $i $name) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- end }}

{{/*
The loop the sidecar's container runs: the pool program, started again after a pause that doubles from 1 to 30 seconds
and starts over after a run of more than 60 seconds, the values of the supervisor that launches the child. A pool
process that exits ends its session and nothing else, so the container stays up. The exit code 2
of the pool program, which means bad arguments, ends the loop with 2. SIGTERM and SIGINT are passed to the running
process and, once it has ended, end the loop with 0.
*/}}
{{- define "reeve.defaultPool.script" -}}
child=
stopping=
delay=1
trap 'stopping=1; [ -z "$child" ] || kill -TERM "$child" 2>/dev/null' TERM INT
run() {
  "$@" &
  child=$!
  [ -z "$stopping" ] || kill -TERM "$child" 2>/dev/null
  code=0
  wait "$child" || code=$?
  if [ -n "$stopping" ]; then
    wait "$child" 2>/dev/null
    exit 0
  fi
  return "$code"
}
while :; do
  started=$(date +%s)
  code=0
  run dotnet /app/Reeve.PluginHost.dll || code=$?
  [ "$code" -ne 2 ] || exit 2
  [ $(( $(date +%s) - started )) -le 60 ] || delay=1
  run sleep "$delay"
  delay=$(( delay * 2 ))
  [ "$delay" -le 30 ] || delay=30
done
{{- end -}}

{{/*
The sidecar container of the backend pod: the pool program of the backend's own image, connected to the backend over
the pod's loopback address as every pool that connects. It mounts nothing of the backend's.
*/}}
{{- define "reeve.defaultPool.container" -}}
{{- $env := concat (list (dict "name" "XDG_CACHE_HOME" "value" "/tmp/.cache")) (.Values.defaultPool.extraEnv | default list) -}}
{{- include "reeve.pool.container" (dict "root" . "name" "default-pool" "id" "default" "url" "http://127.0.0.1:8080" "script" (include "reeve.defaultPool.script" .) "restartPolicy" "Always" "extraEnv" $env "resources" .Values.defaultPool.resources "tokenVolume" "default-pool-token" "filesVolume" "default-pool-files" "tmpVolume" "default-pool-tmp") -}}
{{- end -}}

{{- define "reeve.defaultPool.volumes" -}}
{{- include "reeve.pool.volumes" (dict "tokenVolume" "default-pool-token" "filesVolume" "default-pool-files" "tmpVolume" "default-pool-tmp" "secretName" (include "reeve.defaultPool.tokenSecretName" .) "secretKey" (include "reeve.defaultPool.tokenSecretKey" .)) -}}
{{- end -}}
