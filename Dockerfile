# syntax=docker/dockerfile:1
# =============================================================================
# Clubdeck Cloud Unified Image (debian:bookworm-slim)
# Runs identically on Railway, Ubuntu VPS, and Local Docker.
#
# Security & Architecture Invariants:
# - Does NOT bundle C++ telegram-bot-api (uses https://api.telegram.org by default).
# - Does NOT embed profile.json, bot tokens, or bootstrap keys (enforced at build time).
# - Supervises PulseAudio (enable-shm=no) -> Xvfb -> Clubdeck Electron -> Headless LibVLC
#   -> Unified Kestrel (0.0.0.0:${PORT:-8787}) under tini (PID 1).
# - CDP stays strictly bound to 127.0.0.1:9222 inside the container.
# =============================================================================

FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS dotnet-build
WORKDIR /build

COPY src/Clubdeck.Linux.Core/Clubdeck.Linux.Core.csproj src/Clubdeck.Linux.Core/
COPY src/Clubdeck.Cloud.Host/Clubdeck.Cloud.Host.csproj src/Clubdeck.Cloud.Host/
RUN dotnet restore src/Clubdeck.Cloud.Host/Clubdeck.Cloud.Host.csproj

COPY src/Clubdeck.Linux.Core/ src/Clubdeck.Linux.Core/
COPY src/Clubdeck.Cloud.Host/ src/Clubdeck.Cloud.Host/
COPY src/ClubdeckMediaPlayer/Models/ src/ClubdeckMediaPlayer/Models/
COPY src/ClubdeckMediaPlayer/Services/ src/ClubdeckMediaPlayer/Services/
COPY src/ClubdeckMediaPlayer/MiniApp/ src/ClubdeckMediaPlayer/MiniApp/

RUN dotnet publish src/Clubdeck.Cloud.Host/Clubdeck.Cloud.Host.csproj \
    -c Release \
    -o /out/cloud-host \
    --no-restore

# =============================================================================
# Git LFS assets: fetch any vendor/ file that arrived as an LFS pointer
# =============================================================================
FROM python:3.12-slim-bookworm AS lfs-assets
ARG LFS_URL=https://github.com/poyaps2015/clubdeck-mediaplayer-linux.git/info/lfs
COPY vendor/clubdeck/ /vendor/clubdeck/
COPY scripts/fetch-lfs.py /usr/local/bin/fetch-lfs.py
RUN python3 /usr/local/bin/fetch-lfs.py /vendor/clubdeck "$LFS_URL"

# =============================================================================
# Stage 2: Minimal Debian Bookworm Runtime (ASP.NET Core 8 on debian:bookworm-slim)
# =============================================================================
FROM mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim AS runtime

ENV DEBIAN_FRONTEND=noninteractive \
    DOTNET_RUNNING_IN_CONTAINER=true \
    CDMP_DATA_DIR=/data \
    CDMP_RUNTIME_DIR=/tmp/cdmp-runtime \
    CDMP_CLUBDECK_PATH=/opt/clubdeck/clubdeck \
    CDMP_MANAGE_PULSEAUDIO=true \
    CDMP_MANAGE_XVFB=true \
    CDMP_MANAGE_CLUBDECK=true \
    CDMP_XVFB_DISPLAY=:99 \
    CDMP_XVFB_SCREEN=1024x768x24 \
    CDMP_CDP_PORT=9222 \
    # Verified in isolated benchmark: --disable-gpu --disable-dev-shm-usage cuts startup by 62%
    # and eliminates /dev/shm growth while keeping SwiftShader WebGL1/2 + Agora WebRTC intact.
    CDMP_CLUBDECK_EXTRA_FLAGS="--disable-gpu --disable-dev-shm-usage"

RUN apt-get update && apt-get install -y --no-install-recommends \
      tini ca-certificates curl procps util-linux \
      xvfb pulseaudio pulseaudio-utils \
      libvlc5 vlc-plugin-base espeak-ng python3 \
      fonts-dejavu-core fonts-noto-core \
      libasound2 libpulse0 libatk1.0-0 libatk-bridge2.0-0 \
      libgtk-3-0 libcups2 libglib2.0-0 libpango-1.0-0 libcairo2 \
      libnss3 libnspr4 libdrm2 libgbm1 libgl1 \
      libx11-6 libx11-xcb1 libxext6 libxcomposite1 libxdamage1 \
      libxfixes3 libxrandr2 libxss1 libxtst6 libxkbcommon0 \
      libdbus-1-3 libsecret-1-0 \
    && ln -sf /usr/lib/x86_64-linux-gnu/libvlc.so.5 /usr/lib/x86_64-linux-gnu/libvlc.so \
    && ln -sf /usr/lib/x86_64-linux-gnu/libvlccore.so.9 /usr/lib/x86_64-linux-gnu/libvlccore.so \
    && ldconfig \
    && curl -fsSL https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux \
         -o /usr/local/bin/yt-dlp \
    && chmod 0755 /usr/local/bin/yt-dlp \
    && rm -rf /var/lib/apt/lists/*

RUN groupadd --gid 10001 clubdeck \
    && useradd --uid 10001 --gid 10001 --create-home --home-dir /home/clubdeck --shell /usr/sbin/nologin clubdeck \
    && mkdir -p /app /opt/clubdeck /data /tmp/cdmp-runtime \
    && chown -R clubdeck:clubdeck /app /data /tmp/cdmp-runtime

# Copy unpacked Linux Clubdeck 2.6.5 runtime staged by scripts/stage-docker-context.sh
COPY --from=lfs-assets --chown=clubdeck:clubdeck /vendor/clubdeck/ /opt/clubdeck/
COPY --from=dotnet-build --chown=clubdeck:clubdeck /out/cloud-host/ /app/
COPY docker/docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod 0755 /usr/local/bin/docker-entrypoint.sh /opt/clubdeck/clubdeck \
    && test "$(od -An -N4 -tx1 /opt/clubdeck/clubdeck | tr -d '[:space:]')" = "7f454c46" \
    && ! grep -RIl --binary-files=without-match '^version https://git-lfs.github.com/spec/v1$' /opt/clubdeck | grep -q . \
    && ! find /app /opt/clubdeck -iname 'profile.json' -o -iname '*.enc' -o -iname 'telegram-bot-linux.json' | grep -q .

WORKDIR /app
EXPOSE 8787

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/docker-entrypoint.sh"]
