import Fastify, { type FastifyError, type FastifyInstance } from 'fastify';
import cors from '@fastify/cors';
import websocket from '@fastify/websocket';
import type { WebSocket } from 'ws';
import { loadConfig, type RelayConfig } from './config.js';
import { ApiError, ErrorCodes } from './errors.js';
import { Relay } from './relay.js';
import { registerAuditRoutes, registerSessionRoutes } from './routes/audit.js';
import { registerDeviceRoutes } from './routes/devices.js';
import { registerHealthRoutes } from './routes/health.js';
import { registerPairingRoutes } from './routes/pairing.js';
import { registerTaskRoutes } from './routes/tasks.js';
import { registerToolRoutes } from './routes/tools.js';

export interface BuiltApp {
  app: FastifyInstance;
  relay: Relay;
  config: RelayConfig;
}

/**
 * Build a fully wired Fastify application. Used by src/index.ts for the real
 * server and directly by the server test-suite.
 */
export async function createApp(opts: { config?: Partial<RelayConfig> } = {}): Promise<BuiltApp> {
  const base = loadConfig();
  const config: RelayConfig = {
    ...base,
    ...(opts.config ?? {}),
    limits: { ...base.limits, ...(opts.config?.limits ?? {}) },
  };
  const relay = new Relay(config);

  const app = Fastify({
    logger:
      config.logLevel === 'silent'
        ? false
        : {
            level: config.logLevel,
            redact: {
              paths: ['req.headers.authorization', 'req.headers["x-claim-secret"]', 'headers.authorization'],
              censor: '[redacted]',
            },
          },
    bodyLimit: 4 * 1024 * 1024,
    trustProxy: true,
    ajv: {
      customOptions: {
        coerceTypes: 'array',
        useDefaults: true,
        removeAdditional: false,
        allErrors: true,
      },
    },
  });

  await app.register(cors, {
    origin: true,
    methods: ['GET', 'POST', 'OPTIONS'],
    allowedHeaders: ['Content-Type', 'Authorization', 'X-Claim-Secret'],
    exposedHeaders: ['Retry-After', 'Location'],
    maxAge: 600,
  });

  await app.register(websocket, {
    options: { maxPayload: 4 * 1024 * 1024 },
  });

  // Global per-IP ceiling for every /v1 route. Stricter buckets live in routes.
  app.addHook('onRequest', async (req) => {
    const path = (req.url.split('?')[0] ?? '').toLowerCase();
    if (path === '' || path === '/' || path === '/health' || !path.startsWith('/v1/')) return;
    const result = relay.limiter.check(`public:${req.ip}`, config.limits.publicPerMinute, 60_000);
    if (!result.allowed) {
      throw new ApiError(429, ErrorCodes.RATE_LIMITED, `Rate limit exceeded. Retry after ${result.retryAfterSeconds} seconds.`, {
        retry_after_seconds: result.retryAfterSeconds,
      });
    }
  });

  app.setErrorHandler((err: FastifyError & { validation?: unknown }, req, reply) => {
    if (err instanceof ApiError) {
      const details = err.details as Record<string, unknown> | undefined;
      if (details && typeof details.retry_after_seconds === 'number') {
        reply.header('retry-after', String(details.retry_after_seconds));
      }
      return reply.code(err.statusCode).send({
        error: { code: err.code, message: err.message, ...(err.details !== undefined ? { details: err.details } : {}) },
        request_id: req.id,
      });
    }
    if (err.validation) {
      return reply.code(400).send({
        error: { code: ErrorCodes.INVALID_REQUEST, message: err.message, details: err.validation },
        request_id: req.id,
      });
    }
    if (err.code === 'FST_ERR_CTP_INVALID_JSON_BODY' || err.code === 'FST_ERR_CTP_EMPTY_JSON_BODY' || err instanceof SyntaxError) {
      return reply.code(400).send({
        error: { code: ErrorCodes.INVALID_JSON, message: 'Request body must be valid JSON.' },
        request_id: req.id,
      });
    }
    if (err.code === 'FST_ERR_CTP_BODY_TOO_LARGE') {
      return reply.code(413).send({
        error: { code: 'PAYLOAD_TOO_LARGE', message: 'Request body exceeds the 4 MB limit.' },
        request_id: req.id,
      });
    }
    if (err.code === 'FST_ERR_CTP_INVALID_MEDIA_TYPE') {
      return reply.code(415).send({
        error: { code: 'UNSUPPORTED_MEDIA_TYPE', message: 'Send Content-Type: application/json.' },
        request_id: req.id,
      });
    }
    const status = typeof err.statusCode === 'number' && err.statusCode >= 400 && err.statusCode < 500 ? err.statusCode : 500;
    if (status >= 500) req.log.error({ err }, 'unhandled error');
    return reply.code(status).send({
      error: { code: status === 500 ? ErrorCodes.INTERNAL_ERROR : 'REQUEST_ERROR', message: status === 500 ? 'Unexpected server error.' : err.message },
      request_id: req.id,
    });
  });

  app.setNotFoundHandler((req, reply) =>
    reply.code(404).send({
      error: { code: ErrorCodes.NOT_FOUND, message: `Route ${req.method} ${req.url.split('?')[0]} not found.` },
      request_id: req.id,
    }),
  );

  registerHealthRoutes(app, relay);
  registerDeviceRoutes(app, relay);
  registerPairingRoutes(app, relay);
  registerToolRoutes(app, relay);
  registerTaskRoutes(app, relay);
  registerAuditRoutes(app, relay);
  registerSessionRoutes(app, relay);

  // ------------------------------------------------------------- WebSockets
  app.get('/ws/device', { websocket: true }, (socket, req) => {
    relay.hub.handleDeviceSocket(socket as unknown as WebSocket, req.raw);
  });
  app.get('/ws/ai', { websocket: true }, (socket, req) => {
    relay.hub.handleAiSocket(socket as unknown as WebSocket, req.raw);
  });

  app.addHook('onClose', async () => {
    relay.stop();
  });

  relay.start();
  return { app, relay, config };
}
