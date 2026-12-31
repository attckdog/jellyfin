# Replaces the server and web client inside an existing Jellyfin image. Everything else stays the same:
# ffmpeg, GPU drivers, paths, ports, environment variables and the start command.
#
# The build context needs "server" (linux-x64 publish output) and "web" (jellyfin-web dist).

ARG JELLYFIN_VERSION=12.4

# Drop-in replacement for jellyfin/jellyfin
FROM jellyfin/jellyfin:${JELLYFIN_VERSION} AS official
RUN rm -rf /jellyfin/*
COPY server /jellyfin
COPY web /jellyfin/jellyfin-web
RUN chmod 755 /jellyfin/jellyfin
LABEL org.opencontainers.image.source="https://github.com/attckdog/jellyfin" \
      org.opencontainers.image.url="https://github.com/attckdog/jellyfin" \
      org.opencontainers.image.title="Jellyfin with federation"

# Drop-in replacement for linuxserver/jellyfin
FROM linuxserver/jellyfin:version-${JELLYFIN_VERSION}ubu2604 AS linuxserver
RUN rm -rf /usr/lib/jellyfin/bin/* /usr/share/jellyfin/web/*
COPY server /usr/lib/jellyfin/bin
COPY web /usr/share/jellyfin/web
RUN chmod 755 /usr/lib/jellyfin/bin/jellyfin && rm -f /usr/lib/jellyfin/bin/libcoreclrtraceptprovider.so
LABEL org.opencontainers.image.source="https://github.com/attckdog/jellyfin" \
      org.opencontainers.image.url="https://github.com/attckdog/jellyfin" \
      org.opencontainers.image.title="Jellyfin with federation"
