# Pinned base: hotio/sonarr release-bbbe63a (4.0.16.2944), the same base the previous custom image used.
# Only s6/init and the runtime layout come from it; everything in /app/bin is replaced below.
# Don't use :latest — if hotio moves on, our binaries would be mixed with a different base.
FROM ghcr.io/hotio/sonarr@sha256:20cf6013b2b35c035f9ce7d5e8149eccf03c933c58ea40a9bd397e57a6dee714

# Replace the stock binaries and UI entirely, so no stale files from the base version are left behind.
RUN rm -rf /app/bin
COPY _publish/ /app/bin/
COPY _output/UI/ /app/bin/UI/
