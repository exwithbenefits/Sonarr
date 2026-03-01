FROM ghcr.io/hotio/sonarr:latest
# Overlay optimized binaries from perf/large-library-optimizations branch
COPY _publish/ /app/bin/
