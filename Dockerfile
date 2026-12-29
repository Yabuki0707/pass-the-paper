# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ENV DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

WORKDIR /src

# Copy project files first for better layer caching.
COPY NaWoZhiLai.slnx ./
COPY src/Nwzl.Core/Nwzl.Core.csproj src/Nwzl.Core/
COPY src/Nwzl.Cli/Nwzl.Cli.csproj src/Nwzl.Cli/

RUN case "${TARGETARCH:-amd64}" in \
        arm64) RID="linux-arm64" ;; \
        *) RID="linux-x64" ;; \
    esac && \
    dotnet restore src/Nwzl.Cli/Nwzl.Cli.csproj -r "$RID"

COPY src/ src/
COPY web/ web/

RUN case "${TARGETARCH:-amd64}" in \
        arm64) RID="linux-arm64" ;; \
        *) RID="linux-x64" ;; \
    esac && \
    dotnet publish src/Nwzl.Cli/Nwzl.Cli.csproj \
        -c Release \
        -r "$RID" \
        --no-self-contained \
        --no-restore \
        -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    ASPNETCORE_URLS=""

RUN apt-get update && \
    apt-get install -y --no-install-recommends ffmpeg curl ca-certificates && \
    rm -rf /var/lib/apt/lists/* && \
    groupadd --system --gid 10001 nwzl && \
    useradd --system --uid 10001 --gid nwzl --home-dir /data --no-create-home --shell /usr/sbin/nologin nwzl && \
    mkdir -p /app /data && \
    chown -R nwzl:nwzl /app /data

WORKDIR /app
COPY --from=build --chown=nwzl:nwzl /out /app

USER nwzl
VOLUME ["/data"]
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8080/api/health || exit 1

ENTRYPOINT ["dotnet", "/app/nwzl.dll"]
CMD ["serve", "--config", "/data/nwzl.json", "--host", "0.0.0.0", "--port", "8080", "--allow-lan"]
