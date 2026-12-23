# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
ARG DOTNET_SDK_IMAGE
ARG POOL_IMAGE=reeve-e2e-plugin-pool:local
FROM ${POOL_IMAGE} AS pool
FROM ${DOTNET_SDK_IMAGE} AS build
ARG SDK_VERSION
WORKDIR /plugin
RUN dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path /tools
RUN openssl genpkey -algorithm ML-DSA-65 -out /key.pem \
 && mkdir /out \
 && openssl pkey -in /key.pem -pubout -outform DER | tail -c 1952 | openssl base64 -A > /out/public-key
COPY --from=pool /app/native/libreeve.so.1 /usr/local/lib/
COPY lamp.c reeve.h reeve-plugin.json ./
RUN platform="linux-$(uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')" \
 && for version in 1.0.0 1.1.0; do \
      mkdir "build-${version}" \
      && gcc -std=c17 -O2 -s -Wall -Wextra -Werror "-DLAMP_VERSION=\"${version}\"" -Wl,--allow-shlib-undefined \
           -o "build-${version}/lamp" lamp.c -l:libreeve.so.1 \
      && /tools/reeve-plugindev pack --build "${platform}=build-${version}" --version "${version}" \
           --key /key.pem --signed-by e2e --out "/out/${version}" \
      || exit 1; \
    done

FROM scratch
USER 65534:65534
COPY --from=build /out /
