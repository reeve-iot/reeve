# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
ARG TARGETPLATFORM
ARG BUILDPLATFORM

ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0.0@sha256:529e320c926237e4e65460db697c580d8f83c0c573bb340e6846a7e8d46cb8bf
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112

FROM ${DOTNET_ASPNET_IMAGE} AS runtime-base
COPY backend/docker/runtime-deps.sh /opt/reeve-base/runtime-deps.sh
RUN sh /opt/reeve-base/runtime-deps.sh \
 && sha256sum /opt/reeve-base/runtime-deps.sh | cut -d' ' -f1 > /opt/reeve-base/runtime.sha256

FROM ${DOTNET_SDK_IMAGE} AS sdk-runtimes
RUN dotnet --list-runtimes | cut -d' ' -f1,2 > /sdk-runtimes

FROM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /src

COPY ["Directory.Packages.props", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["tools/third-party-notices/ThirdPartyNotices.targets", "tools/third-party-notices/"]

COPY ["backend/src/Reeve.Api/Reeve.Api.csproj", "backend/src/Reeve.Api/"]
COPY ["backend/src/Reeve.Api.Contracts/Reeve.Api.Contracts.csproj", "backend/src/Reeve.Api.Contracts/"]
COPY ["backend/src/Reeve.Application/Reeve.Application.csproj", "backend/src/Reeve.Application/"]
COPY ["backend/src/Reeve.Contracts/Reeve.Contracts.csproj", "backend/src/Reeve.Contracts/"]
COPY ["backend/src/Reeve.Discovery.Contracts/Reeve.Discovery.Contracts.csproj", "backend/src/Reeve.Discovery.Contracts/"]
COPY ["backend/src/Reeve.Domain/Reeve.Domain.csproj", "backend/src/Reeve.Domain/"]
COPY ["backend/src/Reeve.Egress/Reeve.Egress.csproj", "backend/src/Reeve.Egress/"]
COPY ["backend/src/Reeve.Infrastructure/Reeve.Infrastructure.csproj", "backend/src/Reeve.Infrastructure/"]
COPY ["backend/src/Reeve.Infrastructure/ExtismRuntime.targets", "backend/src/Reeve.Infrastructure/"]
COPY ["backend/src/Reeve.PluginAbstractions/Reeve.PluginAbstractions.csproj", "backend/src/Reeve.PluginAbstractions/"]
COPY ["backend/src/Reeve.PluginAuthoring/Reeve.PluginAuthoring.csproj", "backend/src/Reeve.PluginAuthoring/"]
COPY ["backend/src/Reeve.PluginDeployment/Reeve.PluginDeployment.csproj", "backend/src/Reeve.PluginDeployment/"]
COPY ["backend/src/Reeve.PluginObservation/Reeve.PluginObservation.csproj", "backend/src/Reeve.PluginObservation/"]
COPY ["backend/src/Reeve.PluginHost/Reeve.PluginHost.csproj", "backend/src/Reeve.PluginHost/"]
COPY ["backend/src/Reeve.PluginHost.Protocol/Reeve.PluginHost.Protocol.csproj", "backend/src/Reeve.PluginHost.Protocol/"]
COPY ["backend/src/Reeve.PluginPackaging/Reeve.PluginPackaging.csproj", "backend/src/Reeve.PluginPackaging/"]
COPY ["services/adapter-protocol/Reeve.Adapters.Protocol/Reeve.Adapters.Protocol.csproj", "services/adapter-protocol/Reeve.Adapters.Protocol/"]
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
COPY tools/analyzers/ tools/analyzers/
COPY services/adapter-protocol/ services/adapter-protocol/
COPY schemas/deployment.schema.json schemas/deployment.schema.json
ARG VERSION=""
ARG FILE_VERSION=""
ARG REEVE_ROLL_FROM=""
WORKDIR "/src/backend/src/Reeve.Api"
RUN VERSION_ARGS=""; \
    if [ -n "$VERSION" ]; then VERSION_ARGS="-p:Version=${VERSION%%+*} -p:InformationalVersion=$VERSION"; fi; \
    if [ -n "$FILE_VERSION" ]; then VERSION_ARGS="$VERSION_ARGS -p:FileVersion=$FILE_VERSION"; fi; \
    if [ -n "$REEVE_ROLL_FROM" ]; then VERSION_ARGS="$VERSION_ARGS -p:ReeveRollFrom=$REEVE_ROLL_FROM"; fi; \
    dotnet publish "Reeve.Api.csproj" -c Release -r "$(cat /src/.rid)" -p:ReeveExtismRuntimeRid="$(cat /src/.rid)" --no-self-contained \
      -p:PublishReadyToRun=true -o /app/publish $VERSION_ARGS

RUN mkdir -p /app/plugins

FROM build AS e2e-build
RUN VERSION_ARGS=""; \
    if [ -n "$VERSION" ]; then VERSION_ARGS="-p:Version=${VERSION%%+*} -p:InformationalVersion=$VERSION"; fi; \
    if [ -n "$FILE_VERSION" ]; then VERSION_ARGS="$VERSION_ARGS -p:FileVersion=$FILE_VERSION"; fi; \
    if [ -n "$REEVE_ROLL_FROM" ]; then VERSION_ARGS="$VERSION_ARGS -p:ReeveRollFrom=$REEVE_ROLL_FROM"; fi; \
    dotnet publish "/src/backend/src/Reeve.Api.E2E/Reeve.Api.E2E.csproj" -c Release -r "$(cat /src/.rid)" -p:ReeveExtismRuntimeRid="$(cat /src/.rid)" --no-self-contained \
      -o /app/e2e $VERSION_ARGS

FROM runtime-base AS final
LABEL org.opencontainers.image.licenses="MIT"
WORKDIR /app
EXPOSE 8080
COPY LICENSE /usr/share/licenses/reeve/LICENSE
COPY --from=sdk-runtimes /sdk-runtimes /opt/reeve-base/sdk-runtimes
COPY backend/docker/runtime-deps.sh backend/docker/prepare-runtime.sh /opt/reeve-base/
RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    sh /opt/reeve-base/prepare-runtime.sh \
 && sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md
COPY --from=build /app/publish .
COPY --from=build --chown=app:app /app/plugins ./plugins
RUN printf '\n## Operating system packages\n\nThe operating system packages of this image, with their licences and the written offer for their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`.\n' >> /app/THIRD-PARTY-NOTICES.md
USER app
RUN dotnet /app/Reeve.PluginHost.dll; rc=$?; [ "$rc" -eq 2 ] || { echo "Reeve.PluginHost.dll exited with $rc instead of 2, the code for bad arguments: the published output cannot start the pool process." >&2; exit 1; }
RUN [ -f /app/Reeve.PluginHost.deps.json ] || { echo "Reeve.PluginHost.deps.json is missing from the published output: the pool process resolves its assemblies from it." >&2; exit 1; }
ENTRYPOINT ["dotnet", "Reeve.Api.dll"]

FROM final AS e2e
COPY --from=e2e-build /app/e2e/Reeve.Api.E2E.dll .

FROM final AS production
