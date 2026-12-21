# syntax=docker/dockerfile:1.19
FROM ghcr.io/jqlang/jq:1.8.2@sha256:b9c68867e5766576263a222e91db3de422d802069c7af70440e667a95344e486 AS jq
FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-resolute-amd64@sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153

ARG SOURCE_DATE_EPOCH=0
ARG VCS_REVISION=unknown
ARG ADDON_VERSION
LABEL org.opencontainers.image.title="Overwatch" \
      org.opencontainers.image.version="${ADDON_VERSION}" \
      org.opencontainers.image.source="https://github.com/MudXtra/Overwatch" \
      org.opencontainers.image.revision="${VCS_REVISION}"

ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    HOME=/tmp

WORKDIR /opt/dashboard
COPY --chown=0:0 artifacts/stage4-image/server/ ./
COPY --from=jq --chown=0:0 --chmod=0555 /jq /usr/local/bin/jq
# Copy files, not export-umask-dependent ancestors over the base /usr directories.
# Preserve the pinned base root-owned 0755 directories and explicit read-only executables.
COPY --chown=0:0 --chmod=0555 deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-entrypoint \
    deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-healthcheck /usr/local/bin/

EXPOSE 8099
VOLUME ["/data"]
USER 0:0
HEALTHCHECK --interval=10s --timeout=3s --start-period=20s --retries=3 CMD ["/usr/local/bin/dashboard-healthcheck"]
ENTRYPOINT ["/usr/local/bin/dashboard-entrypoint"]
