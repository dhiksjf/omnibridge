# OmniBridge relay - production image.
# Build context: repository root.  docker build -f deployment/Dockerfile -t omnibridge-relay .
# syntax=docker/dockerfile:1

# ------------------------------------------------------------------ build stage
FROM node:22-alpine AS build
WORKDIR /src

COPY server/package.json server/package-lock.json ./server/
RUN cd server && npm ci --no-audit --no-fund

COPY shared ./shared
COPY scripts ./scripts
COPY docs ./docs
COPY server ./server

# prebuild runs scripts/sync-shared.mjs (shared/protocol/tools.json -> server/src/generated),
# then tsc emits server/dist including the generated catalog.
RUN cd server && npm run build && npm prune --omit=dev

# ------------------------------------------------------------------ runtime stage
FROM node:22-alpine AS runtime
ENV NODE_ENV=production \
    HOST=0.0.0.0 \
    PORT=8000 \
    OMNI_DATA_DIR=/data
WORKDIR /app

RUN mkdir -p /data && chown -R node:node /app /data

COPY --from=build --chown=node:node /src/server/package.json ./package.json
COPY --from=build --chown=node:node /src/server/node_modules ./node_modules
COPY --from=build --chown=node:node /src/server/dist ./dist

USER node
EXPOSE 8000

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD node -e "fetch('http://127.0.0.1:' + (process.env.PORT || 8000) + '/health').then(r => process.exit(r.ok ? 0 : 1)).catch(() => process.exit(1))"

CMD ["node", "dist/index.js"]
