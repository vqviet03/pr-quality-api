# One image for API + web Portal + embedded worker/runner (same origin for session cookies, SSE and the Runbox iframe).
# The runner needs Node and Chromium for Playwright scenarios and util-linux (setpriv, prlimit, unshare) for the sandbox.
# Web source: ./web if present in the build context, otherwise WEB_REPO@WEB_REF is cloned.

FROM mirror.gcr.io/library/node:22-bookworm-slim AS web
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
RUN rm -rf web && dotnet publish src/PrQuality.Api/PrQuality.Api.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY --from=web /usr/local/bin/node /usr/local/bin/node
COPY --from=web /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && apt-get update && apt-get install -y --no-install-recommends ca-certificates util-linux \
 && npm i -g playwright@1.63.0 && npx playwright install --with-deps chromium \
 && rm -rf /var/lib/apt/lists/* /root/.npm
ENV NODE_PATH=/usr/local/lib/node_modules \
    ASPNETCORE_URLS=http://+:8080 \
    App__StaticRoot=/app/web \
    Runner__Root=/tmp/prq-runner
WORKDIR /app
COPY --from=build /out .
COPY --from=web /web/apps/shell/dist ./web
EXPOSE 8080
ENTRYPOINT ["dotnet", "PrQuality.Api.dll"]
