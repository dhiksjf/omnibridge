import type { FastifyInstance, FastifyRequest } from 'fastify';
import { ApiError, ErrorCodes } from '../errors.js';
import { requireDevice } from '../http/auth.js';
import { enforceLimit, sessionSummary } from '../http/views.js';
import type { Relay } from '../relay.js';
import type { PairingClaimRecord, PairingCodeRecord } from '../types.js';
import { generatePairingCode, normalizePairingCode, randomToken, safeEqual, sha256Hex, uuid } from '../util/crypto.js';

const claimSchema = {
  type: 'object',
  required: ['code', 'client_name'],
  additionalProperties: false,
  properties: {
    code: { type: 'string', minLength: 4, maxLength: 32 },
    client_name: { type: 'string', minLength: 1, maxLength: 64 },
  },
} as const;

function claimSecretFromRequest(req: FastifyRequest): string | null {
  const q = (req.query ?? {}) as Record<string, unknown>;
  if (typeof q.secret === 'string' && q.secret.length > 0) return q.secret;
  const header = req.headers['x-claim-secret'];
  if (typeof header === 'string' && header.length > 0) return header;
  return null;
}

export function registerPairingRoutes(app: FastifyInstance, relay: Relay): void {
  // --------------------------------------------------- create a pairing code
  app.post('/v1/pairing/sessions', async (req, reply) => {
    enforceLimit(relay, req, 'pairing_session', relay.config.limits.pairingSessionPerMinute, 60_000);
    const device = requireDevice(relay, req);
    const state = relay.store.state;
    const nowMs = Date.now();
    const now = new Date(nowMs).toISOString();
    const expiresAt = new Date(nowMs + relay.config.pairingTtlSeconds * 1000).toISOString();

    // Only one active code per device: older unused codes are invalidated.
    for (const pairing of Object.values(state.pairings)) {
      if (pairing.device_id === device.device_id && !pairing.used) pairing.used = true;
    }

    let code = generatePairingCode();
    let codeHash = sha256Hex(code);
    for (let attempt = 0; attempt < 5; attempt += 1) {
      const clash = Object.values(state.pairings).some((p) => !p.used && Date.parse(p.expires_at) > nowMs && safeEqual(p.code_hash, codeHash));
      if (!clash) break;
      code = generatePairingCode();
      codeHash = sha256Hex(code);
    }

    const pairing: PairingCodeRecord = {
      pairing_id: uuid(),
      device_id: device.device_id,
      code_hash: codeHash,
      created_at: now,
      expires_at: expiresAt,
      used: false,
      claim_id: null,
    };
    state.pairings[pairing.pairing_id] = pairing;
    relay.store.audit({
      event: 'pairing.code_created',
      actor: 'device',
      device_id: device.device_id,
      ip: req.ip,
      detail: { pairing_id: pairing.pairing_id, expires_at: expiresAt },
    });
    relay.store.persist();
    return reply.code(201).send({
      pairing_id: pairing.pairing_id,
      code,
      expires_at: expiresAt,
      ttl_seconds: relay.config.pairingTtlSeconds,
    });
  });

  // ------------------------------------------------------------- claim a code
  app.post('/v1/pairing/claim', { schema: { body: claimSchema } }, async (req, reply) => {
    enforceLimit(relay, req, 'claim', relay.config.limits.claimPerWindow, relay.config.limits.claimWindowMs);
    const body = req.body as { code: string; client_name: string };
    const state = relay.store.state;
    const nowMs = Date.now();
    const now = new Date(nowMs).toISOString();
    const codeHash = sha256Hex(normalizePairingCode(body.code));

    let active: PairingCodeRecord | null = null;
    let usedMatch: PairingCodeRecord | null = null;
    let expiredMatch: PairingCodeRecord | null = null;
    for (const pairing of Object.values(state.pairings)) {
      if (!safeEqual(pairing.code_hash, codeHash)) continue;
      if (pairing.used) usedMatch = pairing;
      else if (Date.parse(pairing.expires_at) <= nowMs) expiredMatch = pairing;
      else {
        active = pairing;
        break;
      }
    }
    if (!active) {
      if (usedMatch) {
        throw new ApiError(410, ErrorCodes.PAIRING_CODE_USED, 'This pairing code has already been used. Ask the device owner to generate a new one.');
      }
      if (expiredMatch) {
        throw new ApiError(410, ErrorCodes.PAIRING_CODE_EXPIRED, 'This pairing code has expired. Ask the device owner to generate a new one.');
      }
      throw new ApiError(404, ErrorCodes.PAIRING_CODE_INVALID, 'Pairing code not recognised. Check the code shown in the OmniBridge desktop app.');
    }

    const device = state.devices[active.device_id];
    if (!device) {
      throw new ApiError(404, ErrorCodes.PAIRING_CODE_INVALID, 'The device for this pairing code is no longer registered.');
    }
    if (!relay.hub.isOnline(device.device_id)) {
      throw new ApiError(409, ErrorCodes.DEVICE_OFFLINE, 'The device is offline. Wait until OmniBridge shows Connected and try again.');
    }

    const claimId = uuid();
    const claimSecret = randomToken(24);
    const claim: PairingClaimRecord = {
      claim_id: claimId,
      claim_secret_hash: sha256Hex(claimSecret),
      pairing_id: active.pairing_id,
      device_id: device.device_id,
      client_name: body.client_name.trim().slice(0, 64) || 'ai-client',
      status: 'pending_approval',
      created_at: now,
      expires_at: active.expires_at,
      resolved_at: null,
      session_id: null,
      access_token: null,
      delivered_at: null,
    };
    state.claims[claimId] = claim;
    active.used = true;
    active.claim_id = claimId;

    const delivered = relay.hub.sendToDevice(device.device_id, {
      type: 'pairing.request',
      claim_id: claimId,
      client_name: claim.client_name,
      requested_at: now,
      expires_at: claim.expires_at,
    });
    if (!delivered) {
      active.used = false;
      active.claim_id = null;
      delete state.claims[claimId];
      throw new ApiError(409, ErrorCodes.DEVICE_OFFLINE, 'The device went offline before the pairing request could be delivered.');
    }

    relay.store.audit({
      event: 'pairing.claim_created',
      actor: 'anonymous',
      device_id: device.device_id,
      client_name: claim.client_name,
      ip: req.ip,
      detail: { claim_id: claimId },
    });
    relay.store.persist();
    return reply.code(202).send({
      claim_id: claimId,
      claim_secret: claimSecret,
      device_id: device.device_id,
      device_name: device.name,
      status: 'pending_approval',
      created_at: claim.created_at,
      expires_at: claim.expires_at,
      poll_after_ms: 1000,
      message: 'The pairing request is waiting for the local user to approve it in the OmniBridge desktop app.',
    });
  });

  // -------------------------------------------------------------- claim status
  app.get<{ Params: { claim_id: string } }>('/v1/pairing/claims/:claim_id', async (req) => {
    enforceLimit(relay, req, 'public', relay.config.limits.publicPerMinute, 60_000);
    const secret = claimSecretFromRequest(req);
    const claim = relay.store.state.claims[req.params.claim_id];
    if (!claim) throw new ApiError(404, ErrorCodes.CLAIM_NOT_FOUND, 'Pairing claim not found.');
    if (!secret || !safeEqual(claim.claim_secret_hash, sha256Hex(secret))) {
      throw new ApiError(403, ErrorCodes.CLAIM_SECRET_INVALID, 'Missing or invalid claim secret. Send the claim_secret returned by POST /v1/pairing/claim.');
    }

    const nowMs = Date.now();
    if (claim.status === 'pending_approval' && nowMs > Date.parse(claim.expires_at)) {
      claim.status = 'expired';
      claim.resolved_at = new Date(nowMs).toISOString();
      relay.hub.sendToDevice(claim.device_id, { type: 'pairing.expired', claim_id: claim.claim_id });
      relay.store.audit({ event: 'pairing.claim_expired', actor: 'relay', device_id: claim.device_id, client_name: claim.client_name, detail: { claim_id: claim.claim_id } });
      relay.store.persist();
    }

    const device = relay.store.state.devices[claim.device_id];
    const response: Record<string, unknown> = {
      claim_id: claim.claim_id,
      status: claim.status,
      device_id: claim.device_id,
      device_name: device?.name ?? null,
      created_at: claim.created_at,
      expires_at: claim.expires_at,
      resolved_at: claim.resolved_at,
      session_id: claim.session_id,
      access_token: undefined,
      token_type: undefined,
      token_expires_at: undefined,
      delivered: claim.delivered_at !== null,
      poll_after_ms: claim.status === 'pending_approval' ? 1000 : undefined,
    };

    if (claim.status === 'approved' && claim.access_token && claim.session_id) {
      const session = relay.store.state.sessions[claim.session_id];
      response.access_token = claim.access_token;
      response.token_type = 'Bearer';
      response.token_expires_at = session?.expires_at ?? null;
      response.delivered = true;
      // The plaintext access token is handed out exactly once.
      claim.access_token = null;
      claim.delivered_at = new Date().toISOString();
      relay.store.audit({ event: 'pairing.token_delivered', actor: 'anonymous', device_id: claim.device_id, session_id: claim.session_id, client_name: claim.client_name, ip: req.ip });
      relay.store.persist();
      if (session) response.session = sessionSummary(session);
    }
    return response;
  });
}
