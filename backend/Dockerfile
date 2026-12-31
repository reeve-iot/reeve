# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
ARG TARGETPLATFORM
ARG BUILDPLATFORM

ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:547160aa4fcc8db1102b1e06d5765411a8b17ebc889db25da513428ad74b3bb7

FROM ${DOTNET_ASPNET_IMAGE} AS runtime-base
COPY backend/docker/runtime-deps.sh /opt/reeve-base/runtime-deps.sh
RUN sh /opt/reeve-base/runtime-deps.sh \
 && sha256sum /opt/reeve-base/runtime-deps.sh | cut -d' ' -f1 > /opt/reeve-base/runtime.sha256

FROM ${DOTNET_SDK_IMAGE} AS sdk-runtimes
RUN dotnet --list-runtimes | cut -d' ' -f1,2 > /sdk-runtimes

FROM ${DOTNET_SDK_IMAGE} AS sources
WORKDIR /src

COPY ["Directory.Packages.props", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["tools/third-party-notices/ThirdPartyNotices.targets", "tools/third-party-notices/"]

COPY ["backend/src/Reeve.Api/Reeve.Api.csproj", "backend/src/Reeve.Api/"]
COPY ["backend/src/Reeve.Api.Contracts/Reeve.Api.Contracts.csproj", "backend/src/Reeve.Api.Contracts/"]
COPY ["backend/src/Reeve.Application/Reeve.Application.csproj", "backend/src/Reeve.Application/"]
COPY ["backend/src/Reeve.Domain/Reeve.Domain.csproj", "backend/src/Reeve.Domain/"]
COPY ["backend/src/Reeve.Egress/Reeve.Egress.csproj", "backend/src/Reeve.Egress/"]
COPY ["backend/src/Reeve.Infrastructure/Reeve.Infrastructure.csproj", "backend/src/Reeve.Infrastructure/"]
COPY ["backend/src/Reeve.PluginHost.Grains/Reeve.PluginHost.Grains.csproj", "backend/src/Reeve.PluginHost.Grains/"]
COPY ["backend/src/Reeve.PluginHost/Reeve.PluginHost.csproj", "backend/src/Reeve.PluginHost/"]
COPY ["backend/src/Reeve.PluginHost.Protocol/Reeve.PluginHost.Protocol.csproj", "backend/src/Reeve.PluginHost.Protocol/"]
COPY ["backend/src/Reeve.PluginHost.Runtime/Reeve.PluginHost.Runtime.csproj", "backend/src/Reeve.PluginHost.Runtime/"]
COPY ["services/adapter-protocol/Reeve.MatterBridge.Protocol/Reeve.MatterBridge.Protocol.csproj", "services/adapter-protocol/Reeve.MatterBridge.Protocol/"]
ARG TARGETARCH
RUN case "${TARGETARCH:-$(uname -m)}" in \
      amd64|x86_64) echo linux-x64 ;; \
      arm64|aarch64) echo linux-arm64 ;; \
      *) echo "no .NET runtime identifier for architecture ${TARGETARCH:-$(uname -m)}" >&2; exit 1 ;; \
    esac > /src/.rid
RUN dotnet restore "backend/src/Reeve.Api/Reeve.Api.csproj" -r "$(cat /src/.rid)" -p:PublishReadyToRun=true

COPY backend/ backend/
COPY tools/third-party-notices/ tools/third-party-notices/
COPY services/adapter-protocol/ services/adapter-protocol/
ARG VERSION=""
ARG FILE_VERSION=""

FROM sources AS build
WORKDIR "/src/backend/src/Reeve.Api"
RUN set --; \
    if [ -n "$VERSION" ]; then set -- "$@" "-p:Version=${VERSION%%+*}" "-p:InformationalVersion=$VERSION"; fi; \
    if [ -n "$FILE_VERSION" ]; then set -- "$@" "-p:FileVersion=$FILE_VERSION"; fi; \
    dotnet publish "Reeve.Api.csproj" -c Release -r "$(cat /src/.rid)" \
      --no-self-contained \
      -p:PublishReadyToRun=true -o /app/publish "$@"

FROM sources AS native-build
RUN set --; \
    if [ -n "$VERSION" ]; then set -- "$@" "-p:Version=${VERSION%%+*}" "-p:InformationalVersion=$VERSION"; fi; \
    if [ -n "$FILE_VERSION" ]; then set -- "$@" "-p:FileVersion=$FILE_VERSION"; fi; \
    dotnet publish "backend/src/Reeve.PluginHost.Native/Reeve.PluginHost.Native.csproj" \
      -c Release -r "$(cat /src/.rid)" \
      -o /native/publish "$@"
RUN mkdir /native/app \
 && mv /native/publish/libreeve.so /native/app/libreeve.so.1 \
 && sh backend/native/launch/build.sh /native/app/reeve-launch \
 && sed "s/@GLIBC_VERSION@/$(dpkg-query -W -f '${source:Version}' libc6-dev)/" backend/native/THIRD-PARTY-NOTICES.md \
      > /native/app/THIRD-PARTY-NOTICES.md

FROM scratch AS native-symbols
COPY --from=native-build /native/publish/libreeve.so.dbg /

FROM build AS e2e-build
RUN set --; \
    if [ -n "$VERSION" ]; then set -- "$@" "-p:Version=${VERSION%%+*}" "-p:InformationalVersion=$VERSION"; fi; \
    if [ -n "$FILE_VERSION" ]; then set -- "$@" "-p:FileVersion=$FILE_VERSION"; fi; \
    dotnet publish "/src/backend/src/Reeve.Api.E2E/Reeve.Api.E2E.csproj" -c Release -r "$(cat /src/.rid)" \
      --no-self-contained \
      -o /app/e2e "$@"

FROM runtime-base AS final
LABEL org.opencontainers.image.licenses="MIT"
WORKDIR /app
EXPOSE 8080 11111
COPY LICENSE /usr/share/licenses/reeve/LICENSE
COPY --from=sdk-runtimes /sdk-runtimes /opt/reeve-base/sdk-runtimes
COPY backend/docker/runtime-deps.sh backend/docker/prepare-runtime.sh /opt/reeve-base/
RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    sh /opt/reeve-base/prepare-runtime.sh \
 && sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md
COPY --from=build /app/publish .
RUN printf '\n## Operating system packages\n\n%s %s %s\n' \
      'The operating system packages of this image, with their licences' \
      'and the written offer for their source code, are listed in' \
      '`/usr/share/doc/reeve/OS-PACKAGES.md`.' >> /app/THIRD-PARTY-NOTICES.md
USER app
RUN dotnet /app/Reeve.PluginHost.dll; rc=$?; \
    [ "$rc" -eq 2 ] || { \
      echo "Reeve.PluginHost.dll exited with $rc instead of 2, the code for bad arguments:" \
        "the published output cannot start the pool process." >&2; \
      exit 1; }; \
    [ -f /app/Reeve.PluginHost.deps.json ] || { \
      echo "Reeve.PluginHost.deps.json is missing from the published output:" \
        "the pool process resolves its assemblies from it." >&2; \
      exit 1; }
ENTRYPOINT ["dotnet", "Reeve.Api.dll"]

FROM final AS e2e
COPY --from=e2e-build /app/e2e/Reeve.Api.E2E.dll .

FROM final AS plugin-pool
ENV DOTNET_EnableDiagnostics_IPC=0
COPY --from=native-build /native/app /app/native
RUN said="$(/app/native/reeve-launch /tmp /app/native /app/native 0 LD_PRELOAD=libreeve.so.1 -- /usr/bin/true 2>&1)" \
 && [ -z "$said" ] || { \
      echo "a native plugin cannot start in this image: $said" >&2; \
      exit 1; }
ENTRYPOINT ["dotnet", "Reeve.PluginHost.dll"]

FROM final AS production
