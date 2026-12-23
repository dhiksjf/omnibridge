import type { FastifyRequest } from 'fastify';
import { ApiError, ErrorCodes } from '../errors.js';
import type { Relay } from '../relay.js';
import type { DeviceRecord, SessionRecord, TaskRecord } from '../types.js';
import { TERMINAL_STATUSES } from '../types.js';

/** Apply a named rate-limit bucket keyed by client IP. Throws 429 RATE_LIMITED. */
export function enforceLimit(relay: Relay, req: FastifyRequest, bucket: string, limit: number, windowMs: number): void {
  const key = `${bucket}:${req.ip}`;
  const result = relay.limiter.check(key, limit, windowMs);
  if (!result.allowed) {
    throw new ApiError(429, ErrorCodes.RATE_LIMITED, `Rate limit exceeded for ${bucket}. Retry after ${result.retryAfterSeconds} seconds.`, {
      retry_after_seconds: result.retryAfterSeconds,
      limit,
      window_ms: windowMs,
    });
  }
}

export function isOnline(relay: Relay, deviceId: string): boolean {
  return relay.hub.isOnline(deviceId);
}

export function deviceSummary(relay: Relay, device: DeviceRecord): Record<string, unknown> {
  const online = isOnline(relay, device.device_id);
  const tools = device.tools.length > 0 ? device.tools : [];
  return {
    device_id: device.device_id,
    name: device.name,
    os: device.os,
    agent_version: device.agent_version,
    online,
    connected: online,
    connected_since: online ? device.connected_since : null,
    last_seen_at: device.last_seen_at,
    registered_at: device.registered_at,
    workspace: device.workspace,
    tools_count: tools.length,
    permissions: device.permissions,
  };
}

export function sessionSummary(session: SessionRecord): Record<string, unknown> {
  const now = Date.now();
  return {
    session_id: session.session_id,
    device_id: session.device_id,
    client_name: session.client_name,
    created_at: session.created_at,
    expires_at: session.expires_at,
    last_used_at: session.last_used_at,
    revoked_at: session.revoked_at,
    active: !session.revoked_at && Date.parse(session.expires_at) > now,
  };
}

export function taskFinished(task: TaskRecord): boolean {
  return TERMINAL_STATUSES.has(task.status);
}
