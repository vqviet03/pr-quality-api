# API + embedded server runner. The runner needs Node and Chromium for Playwright scenarios and
# util-linux (unshare, setpriv, prlimit) for the Linux sandbox.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/PrQuality.Api/PrQuality.Api.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends curl ca-certificates util-linux gnupg \
 && curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && apt-get install -y --no-install-recommends nodejs \
 && npm i -g playwright@1.63.0 && npx playwright install --with-deps chromium \
 && rm -rf /var/lib/apt/lists/*
ENV NODE_PATH=/usr/lib/node_modules ASPNETCORE_URLS=http://+:8080
WORKDIR /app
COPY --from=build /out .
EXPOSE 8080
ENTRYPOINT ["dotnet", "PrQuality.Api.dll"]
