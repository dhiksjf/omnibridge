import type { FastifyInstance } from 'fastify';
import { ApiError, ErrorCodes } from '../errors.js';
import { extractBearer, requireDevice, requireSession } from '../http/auth.js';
import { enforceLimit, sessionSummary } from '../http/views.js';
import type { Relay } from '../relay.js';
import { safeEqual, sha256Hex } from '../util/crypto.js';

const auditQuerySchema = {
  type: 'object',
  additionalProperties: false,
  properties: {
    limit: { type: 'integer', minimum: 1, maximum: 500, default: 100 },
    offset: { type: 'integer', minimum: 0, maximum: 100000, default: 0 },
  },
} as const;

export function registerAuditRoutes(app: FastifyInstance, relay: Relay): void {
  app.get('/v1/audit', { schema: { querystring: auditQuerySchema } }, async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const token = extractBearer(req);
    if (!token) throw new ApiError(401, ErrorCodes.UNAUTHENTICATED, 'Missing Authorization header.');
    const hash = sha256Hex(token);

    let deviceId: string | null = null;
    for (const session of Object.values(relay.store.state.sessions)) {
      if (safeEqual(session.token_hash, hash)) {
        requireSession(relay, req);
        deviceId = session.device_id;
        break;
      }
    }
    if (!deviceId) {
      deviceId = requireDevice(relay, req).device_id;
    }

    const q = req.query as { limit: number; offset: number };
    const events = relay.store.state.audit
      .filter((e) => e.device_id === deviceId)
      .sort((a, b) => Date.parse(b.ts) - Date.parse(a.ts));
    return { events: events.slice(q.offset, q.offset + q.limit), total: events.length, limit: q.limit, offset: q.offset };
  });
}

export function registerSessionRoutes(app: FastifyInstance, relay: Relay): void {
  app.get('/v1/sessions/current', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const session = requireSession(relay, req);
    return { session: sessionSummary(session) };
  });

  app.post('/v1/sessions/current/revoke', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const session = requireSession(relay, req);
    relay.hub.revokeSession(session, 'revoked_by_session', 'session');
    return { revoked: true, session_id: session.session_id };
  });
}
