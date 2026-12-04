# Three images from one build:
#   --target api       API + worker, no Portal, browser or Node (small; for the e2-micro VM, Runner__Mode=remote).
#                      The Portal is deployed on its own (Vercel, proxying /v1 to the API).
#   --target runner    the runner service: Node, Chromium/Playwright and the sandbox tools (Cloud Run)
#   (default) allinone API + Portal + worker + local runner in one container (single machine, local trial)
# Web source (allinone only): ./web if present in the build context, otherwise WEB_REPO@WEB_REF is cloned
# (pr-quality-web is private: clone it into ./web yourself first). Building api or runner never reads it.

FROM mirror.gcr.io/library/node:22-bookworm-slim AS node

FROM node AS web
ARG WEB_REPO=https://github.com/vqviet03/pr-quality-web.git
ARG WEB_REF=main
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates && rm -rf /var/lib/apt/lists/*
WORKDIR /web
COPY . /ctx
RUN if [ -f /ctx/web/package.json ]; then cp -a /ctx/web/. /web/; else git clone --depth 1 --branch "$WEB_REF" "$WEB_REPO" /web; fi \
 && npm ci --no-audit --no-fund && npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN rm -rf web \
 && dotnet publish src/PrQuality.Api/PrQuality.Api.csproj -c Release -o /out/api \
 && dotnet publish src/PrQuality.RunnerHost/PrQuality.RunnerHost.csproj -c Release -o /out/runner

# Node + Chromium (Playwright) + util-linux (setpriv, prlimit, unshare) for workspaces.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runner-base
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && mkdir -p /etc/postgresql-common \
 && printf 'create_main_cluster = false\n' > /etc/postgresql-common/createcluster.conf \
 && apt-get update && apt-get install -y --no-install-recommends ca-certificates util-linux iproute2 postgresql libnss-wrapper sqlite3 \
 && npm i -g playwright@1.63.0 && npx playwright install --with-deps chromium \
 && rm -rf /var/lib/apt/lists/* /root/.npm
ENV NODE_PATH=/usr/local/lib/node_modules \
    Runner__Root=/tmp/prq-runner

FROM runner-base AS runner
ENV ASPNETCORE_URLS=http://+:8080 \
    Runner__Sandbox=auto
WORKDIR /app
COPY --from=build /out/runner .
EXPOSE 8080
ENTRYPOINT ["dotnet", "PrQuality.RunnerHost.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
# No package installs: the health check below uses bash's /dev/tcp, so building this image never depends on apt mirrors.
COPY deploy/vm/healthcheck.sh /usr/local/bin/prq-healthcheck
# Small heap for a 1 GB machine: workstation GC, conserve memory.
ENV ASPNETCORE_URLS=http://+:8080 \
    Runner__Mode=remote \
    DOTNET_gcServer=0 \
    DOTNET_GCConserveMemory=7 \
    DOTNET_TieredPGO=0
WORKDIR /app
COPY --from=build /out/api .
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 CMD ["bash", "/usr/local/bin/prq-healthcheck"]
ENTRYPOINT ["dotnet", "PrQuality.Api.dll"]

FROM runner-base AS allinone
ENV ASPNETCORE_URLS=http://+:8080 \
    App__StaticRoot=/app/web
WORKDIR /app
COPY --from=build /out/api .
COPY --from=web /web/apps/shell/dist ./web
EXPOSE 8080
ENTRYPOINT ["dotnet", "PrQuality.Api.dll"]
