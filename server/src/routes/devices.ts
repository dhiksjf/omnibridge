import type { FastifyInstance } from 'fastify';
import { catalog } from '../catalog.js';
import { ApiError, ErrorCodes } from '../errors.js';
import { requireAnyActor, requireDevice, requireSession } from '../http/auth.js';
import { deviceSummary, enforceLimit, sessionSummary } from '../http/views.js';
import type { Relay } from '../relay.js';
import type { DeviceRecord } from '../types.js';
import { randomToken, safeEqual, sha256Hex } from '../util/crypto.js';

const registerSchema = {
  type: 'object',
  required: ['device_id', 'name', 'os', 'agent_version', 'enrollment_hash'],
  additionalProperties: false,
  properties: {
    device_id: { type: 'string', pattern: '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$' },
    name: { type: 'string', minLength: 1, maxLength: 64 },
    os: { type: 'string', minLength: 1, maxLength: 64 },
    agent_version: { type: 'string', minLength: 1, maxLength: 32 },
    enrollment_hash: { type: 'string', pattern: '^[0-9a-fA-F]{64}$' },
  },
} as const;

const rotateSchema = {
  type: 'object',
  additionalProperties: false,
  properties: { revoke_sessions: { type: 'boolean' } },
} as const;

const revokeSessionsSchema = {
  type: 'object',
  additionalProperties: false,
  properties: {
    session_id: { type: 'string', minLength: 1, maxLength: 128 },
    all: { type: 'boolean' },
  },
} as const;

const disconnectSchema = {
  type: 'object',
  additionalProperties: false,
  properties: { revoke_sessions: { type: 'boolean' } },
} as const;

interface RegisterBody {
  device_id: string;
  name: string;
  os: string;
  agent_version: string;
  enrollment_hash: string;
}

function requireSelfDevice(relay: Relay, req: { headers: Record<string, unknown> }, deviceId: string): DeviceRecord {
  const device = requireDevice(relay, req as never);
  if (device.device_id !== deviceId) {
    throw new ApiError(403, ErrorCodes.FORBIDDEN_DEVICE, 'This device credential can only manage its own device.');
  }
  return device;
}

export function registerDeviceRoutes(app: FastifyInstance, relay: Relay): void {
  // ------------------------------------------------------------------ register
  app.post('/v1/devices/register', { schema: { body: registerSchema } }, async (req, reply) => {
    enforceLimit(relay, req, 'register', relay.config.limits.registrationPerHour, 60 * 60 * 1000);
    const body = req.body as RegisterBody;
    const deviceId = body.device_id.toLowerCase();
    const enrollmentHash = body.enrollment_hash.toLowerCase();
    const state = relay.store.state;
    const existing = state.devices[deviceId];
    const now = new Date().toISOString();

    if (existing) {
      if (!safeEqual(existing.enrollment_hash, enrollmentHash)) {
        throw new ApiError(409, ErrorCodes.DEVICE_ID_CONFLICT, 'This device_id is already registered with a different enrollment key. Use a new local identity or revoke the old credential from the device.');
      }
      // Re-enrollment from the same local identity: rotate token, revoke sessions.
      const token = randomToken(32);
      existing.device_token_hash = sha256Hex(token);
      existing.name = body.name.slice(0, 64);
      existing.os = body.os.slice(0, 64);
      existing.agent_version = body.agent_version.slice(0, 32);
      const revoked = relay.hub.revokeSessionsForDevice(deviceId, { reason: 'device_re_enrolled' });
      relay.hub.disconnectDevice(deviceId, { revokeSessions: false });
      relay.store.audit({
        event: 'device.re_enrolled',
        actor: 'device',
        device_id: deviceId,
        ip: req.ip,
        detail: { revoked_sessions: revoked.length },
      });
      relay.store.persist();
      return reply.code(200).send({
        device_id: deviceId,
        device_token: token,
        registered_at: existing.registered_at,
        re_enrolled: true,
        revoked_session_ids: revoked,
      });
    }

    const token = randomToken(32);
    const device: DeviceRecord = {
      device_id: deviceId,
      name: body.name.slice(0, 64),
      os: body.os.slice(0, 64),
      agent_version: body.agent_version.slice(0, 32),
      enrollment_hash: enrollmentHash,
      device_token_hash: sha256Hex(token),
      registered_at: now,
      last_seen_at: null,
      connected_since: null,
      workspace: null,
      permissions: null,
      tools: [],
      tools_reported_at: null,
    };
    state.devices[deviceId] = device;
    relay.store.audit({ event: 'device.registered', actor: 'device', device_id: deviceId, ip: req.ip, detail: { name: device.name, os: device.os } });
    relay.store.persist();
    return reply.code(201).send({ device_id: deviceId, device_token: token, registered_at: now, re_enrolled: false });
  });

  // ------------------------------------------------------------ token rotation
  app.post('/v1/devices/token/rotate', { schema: { body: rotateSchema } }, async (req) => {
    enforceLimit(relay, req, 'device', relay.config.limits.devicePerMinute, 60_000);
    const device = requireDevice(relay, req);
    const body = (req.body ?? {}) as { revoke_sessions?: boolean };
    const revoke = body.revoke_sessions !== false;
    const token = randomToken(32);
    device.device_token_hash = sha256Hex(token);
    const revoked = revoke ? relay.hub.revokeSessionsForDevice(device.device_id, { reason: 'device_credential_rotated' }) : [];
    relay.store.audit({
      event: 'device.credential_rotated',
      actor: 'device',
      device_id: device.device_id,
      ip: req.ip,
      detail: { revoked_sessions: revoked.length },
    });
    relay.store.persist();
    return { device_token: token, rotated_at: new Date().toISOString(), revoked_session_ids: revoked };
  });

  // ------------------------------------------------------------ token revocation
  app.post('/v1/devices/token/revoke', async (req) => {
    enforceLimit(relay, req, 'device', relay.config.limits.devicePerMinute, 60_000);
    const device = requireDevice(relay, req);
    const deviceId = device.device_id;
    const revoked = relay.hub.revokeSessionsForDevice(deviceId, { reason: 'device_credential_revoked' });
    const now = new Date().toISOString();
    for (const [id, pairing] of Object.entries(relay.store.state.pairings)) {
      if (pairing.device_id === deviceId) delete relay.store.state.pairings[id];
    }
    for (const claim of Object.values(relay.store.state.claims)) {
      if (claim.device_id === deviceId && claim.status === 'pending_approval') {
        claim.status = 'expired';
        claim.resolved_at = now;
      }
    }
    delete relay.store.state.devices[deviceId];
    relay.hub.disconnectDevice(deviceId, { revokeSessions: false });
    relay.store.audit({
      event: 'device.credential_revoked',
      actor: 'device',
      device_id: deviceId,
      ip: req.ip,
      detail: { revoked_sessions: revoked.length },
    });
    relay.store.persist();
    return { revoked: true, revoked_session_ids: revoked };
  });

  // --------------------------------------------------------------- device list
  app.get('/v1/devices', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const session = requireSession(relay, req);
    const device = relay.store.state.devices[session.device_id];
    return { devices: device ? [deviceSummary(relay, device)] : [] };
  });

  app.get<{ Params: { device_id: string } }>('/v1/devices/:device_id', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const session = requireSession(relay, req);
    if (req.params.device_id !== session.device_id) {
      throw new ApiError(403, ErrorCodes.FORBIDDEN_DEVICE, 'This session is not paired with that device.');
    }
    const device = relay.store.state.devices[session.device_id];
    if (!device) throw new ApiError(404, ErrorCodes.DEVICE_NOT_FOUND, 'Device not found.');
    return {
      device: deviceSummary(relay, device),
      capabilities: {
        protocol_version: catalog.protocol_version,
        tools_count: device.tools.length,
        tools_reported_at: device.tools_reported_at,
        workspace: device.workspace,
        permissions: device.permissions,
      },
    };
  });

  // ---------------------------------------------------------------- tool list
  app.get<{ Params: { device_id: string } }>('/v1/devices/:device_id/tools', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const actor = requireAnyActor(relay, req);
    const actorDeviceId = actor.kind === 'session' ? actor.session.device_id : actor.device.device_id;
    if (actorDeviceId !== req.params.device_id) {
      throw new ApiError(403, ErrorCodes.FORBIDDEN_DEVICE, 'This credential is not valid for that device.');
    }
    const device = relay.store.state.devices[actorDeviceId];
    if (!device) throw new ApiError(404, ErrorCodes.DEVICE_NOT_FOUND, 'Device not found.');
    const reported = device.tools ?? [];
    return {
      device_id: device.device_id,
      protocol_version: catalog.protocol_version,
      source: reported.length > 0 ? 'device' : 'catalog',
      reported_at: device.tools_reported_at,
      tools: reported.length > 0 ? reported : catalog.tools,
    };
  });

  // ------------------------------------------------------------ device sessions
  app.get<{ Params: { device_id: string } }>('/v1/devices/:device_id/sessions', async (req) => {
    enforceLimit(relay, req, 'device', relay.config.limits.devicePerMinute, 60_000);
    const device = requireSelfDevice(relay, req, req.params.device_id);
    const sessions = Object.values(relay.store.state.sessions)
      .filter((s) => s.device_id === device.device_id)
      .sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at))
      .map(sessionSummary);
    return { sessions };
  });

  app.post<{ Params: { device_id: string } }>(
    '/v1/devices/:device_id/sessions/revoke',
    { schema: { body: revokeSessionsSchema } },
    async (req) => {
      enforceLimit(relay, req, 'device', relay.config.limits.devicePerMinute, 60_000);
      const device = requireSelfDevice(relay, req, req.params.device_id);
      const body = (req.body ?? {}) as { session_id?: string; all?: boolean };
      if (body.session_id) {
        const target = relay.store.state.sessions[body.session_id];
        if (!target || target.device_id !== device.device_id) {
          throw new ApiError(404, ErrorCodes.NOT_FOUND, 'Session not found for this device.');
        }
        const revoked = relay.hub.revokeSession(target, 'revoked_by_device') ? [target.session_id] : [];
        relay.hub.notifySessionsRevoked(device.device_id, revoked, 'revoked_by_device');
        return { revoked_session_ids: revoked };
      }
      const revoked = relay.hub.revokeSessionsForDevice(device.device_id, { reason: 'revoked_by_device' });
      relay.hub.notifySessionsRevoked(device.device_id, revoked, 'revoked_by_device');
      return { revoked_session_ids: revoked };
    },
  );

  app.post<{ Params: { device_id: string } }>(
    '/v1/devices/:device_id/disconnect',
    { schema: { body: disconnectSchema } },
    async (req) => {
      enforceLimit(relay, req, 'device', relay.config.limits.devicePerMinute, 60_000);
      const device = requireSelfDevice(relay, req, req.params.device_id);
      const body = (req.body ?? {}) as { revoke_sessions?: boolean };
      const result = relay.hub.disconnectDevice(device.device_id, { revokeSessions: body.revoke_sessions !== false });
      relay.store.audit({
        event: 'device.disconnect_requested',
        actor: 'device',
        device_id: device.device_id,
        ip: req.ip,
        detail: { via: 'rest', revoked_sessions: result.revoked_session_ids.length },
      });
      relay.store.persist();
      return { disconnected: true, ...result };
    },
  );
}
