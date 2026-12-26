# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM node:22-bookworm-slim AS ui
WORKDIR /source/ui
COPY ui/package.json ui/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY ui/ ./
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS app
ARG TARGETARCH
ARG VERSION=0.0.0-dev
ARG REPOSITORY=
WORKDIR /source
COPY global.json NuGet.Config Directory.Build.props ./
COPY src/ src/
COPY --from=ui /source/src/Dvr.Host/wwwroot/ src/Dvr.Host/wwwroot/
RUN dotnet publish src/Dvr.Host -c Release -a "$TARGETARCH" --no-self-contained -p:Version="$VERSION" -p:DebugType=none -o /app
# Only a published image knows where to look for newer versions.
RUN [ -z "$REPOSITORY" ] || printf '{"system":"docker","repository":"%s"}\n' "$REPOSITORY" > /app/update.json

# Ubuntu, because it has both ffmpeg and Comskip.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg comskip curl tini && rm -rf /var/lib/apt/lists/*
COPY --from=app /app /app
COPY LICENSE THIRD-PARTY.md /app/
COPY --chmod=755 packaging/docker/start.sh /start.sh
ENV DVR_STATE_ROOT=/config DVR_MEDIA_ROOT=/media/recordings Dvr__AllowOtherDevices=true
EXPOSE 18743
VOLUME /config
HEALTHCHECK --interval=1m --timeout=10s --start-period=1m CMD curl -fsS http://127.0.0.1:18743/api/v1/setup >/dev/null || exit 1
ENTRYPOINT ["tini", "--", "/start.sh"]
