import type { FastifyRequest } from 'fastify';
import { ApiError, ErrorCodes } from '../errors.js';
import type { Relay } from '../relay.js';
import type { DeviceRecord, SessionRecord } from '../types.js';
import { safeEqual, sha256Hex } from '../util/crypto.js';

export function extractBearer(req: FastifyRequest): string | null {
  const header = req.headers.authorization;
  if (typeof header === 'string') {
    const match = /^Bearer\s+(.+)$/i.exec(header.trim());
    if (match) return match[1]!.trim();
  }
  return null;
}

/** Resolve a session from `Authorization: Bearer <access token>`. */
export function requireSession(relay: Relay, req: FastifyRequest): SessionRecord {
  const token = extractBearer(req);
  if (!token) {
    throw new ApiError(401, ErrorCodes.UNAUTHENTICATED, 'Missing Authorization: Bearer <session access token> header.');
  }
  const hash = sha256Hex(token);
  let found: SessionRecord | null = null;
  for (const session of Object.values(relay.store.state.sessions)) {
    if (safeEqual(session.token_hash, hash)) {
      found = session;
      break;
    }
  }
  if (!found) {
    throw new ApiError(401, ErrorCodes.INVALID_TOKEN, 'The access token is not recognised. Pair with the device to obtain a new one.');
  }
  if (found.revoked_at) {
    throw new ApiError(401, ErrorCodes.SESSION_REVOKED, 'This session has been revoked by the device owner. Pair again to obtain a new access token.');
  }
  if (Date.parse(found.expires_at) <= Date.now()) {
    throw new ApiError(401, ErrorCodes.SESSION_EXPIRED, 'This session has expired. Pair again to obtain a new access token.');
  }
  found.last_used_at = new Date().toISOString();
  return found;
}

/** Resolve a device from `Authorization: Bearer <device token>`. */
export function requireDevice(relay: Relay, req: FastifyRequest): DeviceRecord {
  const token = extractBearer(req);
  if (!token) {
    throw new ApiError(401, ErrorCodes.UNAUTHENTICATED, 'Missing Authorization: Bearer <device token> header.');
  }
  const hash = sha256Hex(token);
  let found: DeviceRecord | null = null;
  for (const device of Object.values(relay.store.state.devices)) {
    if (safeEqual(device.device_token_hash, hash)) {
      found = device;
      break;
    }
  }
  if (!found) {
    throw new ApiError(401, ErrorCodes.INVALID_TOKEN, 'The device credential is not recognised. It may have been revoked or the relay state was reset.');
  }
  return found;
}

export function sameDevice(device: DeviceRecord, deviceId: string): boolean {
  return typeof deviceId === 'string' && device.device_id === deviceId;
}

export type AnyActor =
  | { kind: 'session'; session: SessionRecord }
  | { kind: 'device'; device: DeviceRecord };

/** Accepts either a session access token or a device token. */
export function requireAnyActor(relay: Relay, req: FastifyRequest): AnyActor {
  const token = extractBearer(req);
  if (!token) {
    throw new ApiError(401, ErrorCodes.UNAUTHENTICATED, 'Missing Authorization: Bearer <token> header.');
  }
  const hash = sha256Hex(token);
  for (const session of Object.values(relay.store.state.sessions)) {
    if (safeEqual(session.token_hash, hash)) {
      return { kind: 'session', session: requireSession(relay, req) };
    }
  }
  for (const device of Object.values(relay.store.state.devices)) {
    if (safeEqual(device.device_token_hash, hash)) {
      return { kind: 'device', device };
    }
  }
  throw new ApiError(401, ErrorCodes.INVALID_TOKEN, 'The token is not recognised.');
}
