FROM node:24-bookworm-slim AS node
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS runtime
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && apt-get update && apt-get install -y --no-install-recommends git python3 postgresql ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd -g 10001 orion-dev && useradd -M -u 10001 -g 10001 orion-dev
ENV DOTNET_CLI_HOME=/tmp DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    MSBUILDDISABLENODEREUSE=1 NUGET_PACKAGES=/opt/nuget HOME=/tmp \
    npm_config_cache=/tmp/npm GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
FROM runtime AS setup
WORKDIR /opt/baseline
COPY baseline/ ./
RUN dotnet restore tests/Orion.Tests/Orion.Tests.csproj -p:NuGetAudit=false \
    && npm --prefix web ci --ignore-scripts --no-audit --no-fund \
    && rm -rf src/Orion/obj tests/Orion.Tests/obj

FROM runtime AS sandbox
LABEL org.orion.developer.protocol="3"
COPY --from=setup /opt/nuget /opt/nuget
COPY --from=setup /opt/baseline/web/node_modules /opt/web-deps
COPY runner.py /opt/orion/runner.py
COPY workspace.py /opt/orion/workspace.py
WORKDIR /tmp
USER 10001:10001

FROM sandbox AS worker
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ripgrep \
    && rm -rf /var/lib/apt/lists/*
USER 10001:10001

FROM sandbox AS evaluator
COPY baseline/tests /opt/baseline/tests
COPY checks.py /opt/orion/checks.py
