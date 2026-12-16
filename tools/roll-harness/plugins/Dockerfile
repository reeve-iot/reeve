ARG DOTNET_SDK_IMAGE

FROM ${DOTNET_SDK_IMAGE} AS fixtures
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props ./
COPY tools/Directory.Build.targets tools/
COPY tools/roll-harness/plugins tools/roll-harness/plugins
RUN sh tools/roll-harness/plugins/build.sh /out

FROM scratch
USER 65534:65534
COPY --from=fixtures /out /
