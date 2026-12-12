# syntax=docker/dockerfile:1.7
# Multi-stage build for any service/worker in the solution.
#   docker build -f infrastructure/docker/Dockerfile --build-arg PROJECT=src/Services/Instagram.Feed.Api/Instagram.Feed.Api.csproj -t instagram/feed-api .
# Optional: --build-context extraca=<dir with *.crt> when builds run behind a TLS-intercepting proxy.
ARG RUNTIME_BASE=mcr.microsoft.com/dotnet/aspnet:10.0-noble

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG PROJECT
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN --mount=type=bind,from=extraca,target=/extra-ca \
    (cp /extra-ca/*.crt /usr/local/share/ca-certificates/ 2>/dev/null && update-ca-certificates >/dev/null || true) && \
    dotnet publish "$PROJECT" -c Release -o /app --no-self-contained /p:UseAppHost=false

FROM ${RUNTIME_BASE} AS runtime-base
ARG INSTALL_FFMPEG=false
RUN --mount=type=bind,from=extraca,target=/extra-ca \
    if [ "$INSTALL_FFMPEG" = "true" ]; then \
      (cp /extra-ca/*.crt /usr/local/share/ca-certificates/ 2>/dev/null && update-ca-certificates >/dev/null || true) && \
      sed -i 's|http://|https://|g' /etc/apt/sources.list.d/ubuntu.sources && \
      apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/* && \
      rm -f /usr/local/share/ca-certificates/*.crt && update-ca-certificates --fresh >/dev/null; \
    fi

FROM runtime-base AS final
ARG APP_DLL
ENV APP_DLL=${APP_DLL} ASPNETCORE_HTTP_PORTS=8080 DOTNET_gcServer=1 DOTNET_GCHeapAffinitizeMask=0
WORKDIR /app
COPY --from=build /app .
# Pre-create the optional media work volume mount point so a fresh named volume inherits app ownership.
RUN mkdir -p /var/media-work && chown app:app /var/media-work
USER app
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet /app/$APP_DLL"]
