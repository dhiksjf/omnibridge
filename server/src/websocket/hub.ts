import type { RawData, WebSocket } from 'ws';
import type { Relay } from '../relay.js';
import type { DeviceRecord, SessionRecord, ToolDefinition } from '../types.js';
import { randomToken, safeEqual, sha256Hex, uuid } from '../util/crypto.js';

interface DeviceConn {
  socket: WebSocket;
  authed: boolean;
  deviceId: string | null;
  lastSeen: number;
  authTimer: NodeJS.Timeout | null;
}

interface AiConn {
  socket: WebSocket;
  sessionId: string | null;
  authed: boolean;
  authTimer: NodeJS.Timeout | null;
}

interface SocketLike {
  readyState: number;
  send(data: string): void;
  close(code?: number, reason?: string): void;
  ping?(): void;
  terminate?(): void;
  on(event: string, listener: (...args: any[]) => void): unknown;
}

const WS_OPEN = 1;

/** Per-connection message counter used to drop exact duplicate frames (replay protection). */
const seenMessageIds = new WeakMap<object, Set<string>>();

function isDuplicateFrame(socket: object, msgId: unknown): boolean {
  if (typeof msgId !== 'string' || msgId.length < 4 || msgId.length > 80) return false;
  let set = seenMessageIds.get(socket);
  if (!set) {
    set = new Set();
    seenMessageIds.set(socket, set);
  }
  if (set.has(msgId)) return true;
  set.add(msgId);
  if (set.size > 2000) {
    // Drop the oldest half (Sets preserve insertion order).
    const arr = Array.from(set);
    for (const id of arr.slice(0, 1000)) set.delete(id);
  }
  return false;
}

function sendJson(socket: SocketLike, payload: Record<string, unknown>): boolean {
  if (socket.readyState !== WS_OPEN) return false;
  try {
    socket.send(JSON.stringify(payload));
    return true;
  } catch {
    return false;
  }
}

function headerValue(headers: Record<string, unknown>, name: string): string | null {
  const h = headers[name];
  if (typeof h === 'string') return h;
  if (Array.isArray(h) && typeof h[0] === 'string') return h[0];
  return null;
}

function bearerFromHeaders(headers: Record<string, unknown>): string | null {
  const auth = headerValue(headers, 'authorization');
  if (!auth) return null;
  const match = /^Bearer\s+(.+)$/i.exec(auth.trim());
  return match ? match[1]!.trim() : null;
}

function sanitizeTools(raw: unknown): ToolDefinition[] {
  if (!Array.isArray(raw)) return [];
  const out: ToolDefinition[] = [];
  for (const item of raw.slice(0, 64)) {
    if (!item || typeof item !== 'object') continue;
    const obj = item as Record<string, unknown>;
    if (typeof obj.name !== 'string' || obj.name.length === 0 || obj.name.length > 80) continue;
    let tool: Record<string, unknown> = obj;
    try {
      if (JSON.stringify(obj).length > 6000) {
        tool = {
          name: obj.name,
          title: typeof obj.title === 'string' ? obj.title.slice(0, 120) : undefined,
          description: typeof obj.description === 'string' ? obj.description.slice(0, 2000) : undefined,
          category: typeof obj.category === 'string' ? obj.category.slice(0, 64) : undefined,
          level: typeof obj.level === 'number' ? obj.level : undefined,
        };
      }
    } catch {
      continue;
    }
    out.push(tool as unknown as ToolDefinition);
  }
  return out;
}

function sanitizePermissions(raw: unknown): Record<string, { enabled: boolean; level: number }> | null {
  if (!raw || typeof raw !== 'object') return null;
  const out: Record<string, { enabled: boolean; level: number }> = {};
  for (const [key, value] of Object.entries(raw as Record<string, unknown>).slice(0, 32)) {
    if (!value || typeof value !== 'object') continue;
    const v = value as Record<string, unknown>;
    if (typeof v.enabled !== 'boolean' || typeof v.level !== 'number') continue;
    out[key.slice(0, 64)] = { enabled: v.enabled, level: Math.min(3, Math.max(1, Math.round(v.level))) };
  }
  return out;
}

export class Hub {
  private readonly relay: Relay;
  private readonly deviceConns = new Map<string, DeviceConn>();
  private readonly aiSockets = new Map<string, Set<AiConn>>();
  private readonly heartbeat: NodeJS.Timeout;

  constructor(relay: Relay) {
    this.relay = relay;
    this.heartbeat = setInterval(() => this.heartbeatTick(), relay.config.heartbeatIntervalMs);
    this.heartbeat.unref?.();
  }

  close(): void {
    clearInterval(this.heartbeat);
    for (const conn of this.deviceConns.values()) {
      try {
        conn.socket.close(1001, 'server shutting down');
      } catch {
        // ignore
      }
    }
    for (const set of this.aiSockets.values()) {
      for (const conn of set) {
        try {
          conn.socket.close(1001, 'server shutting down');
        } catch {
          // ignore
        }
      }
    }
    this.deviceConns.clear();
    this.aiSockets.clear();
  }

  isOnline(deviceId: string): boolean {
    const conn = this.deviceConns.get(deviceId);
    return !!conn && conn.socket.readyState === WS_OPEN;
  }

  onlineDeviceIds(): string[] {
    return Array.from(this.deviceConns.keys()).filter((id) => this.isOnline(id));
  }

  // ------------------------------------------------------------ outbound

  sendToDevice(deviceId: string, message: Record<string, unknown>): boolean {
    const conn = this.deviceConns.get(deviceId);
    if (!conn || conn.socket.readyState !== WS_OPEN) return false;
    return sendJson(conn.socket, message);
  }

  emitToSession(sessionId: string, event: Record<string, unknown>): void {
    const set = this.aiSockets.get(sessionId);
    if (!set) return;
    for (const conn of set) {
      if (conn.socket.readyState === WS_OPEN) sendJson(conn.socket, event);
    }
  }

  emitToDeviceSessions(deviceId: string, event: Record<string, unknown>): void {
    const now = Date.now();
    for (const session of Object.values(this.relay.store.state.sessions)) {
      if (session.device_id !== deviceId) continue;
      if (session.revoked_at) continue;
      if (Date.parse(session.expires_at) <= now) continue;
      this.emitToSession(session.session_id, event);
    }
  }

  private heartbeatTick(): void {
    const now = Date.now();
    for (const [deviceId, conn] of this.deviceConns) {
      if (now - conn.lastSeen > this.relay.config.offlineAfterMs) {
        try {
          conn.socket.terminate?.();
        } catch {
          // ignore
        }
        continue;
      }
      try {
        conn.socket.ping?.();
      } catch {
        // ignore
      }
      void deviceId;
    }
  }

  // -------------------------------------------------------- device socket

  handleDeviceSocket(socket: WebSocket, req: { headers: Record<string, unknown> }): void {
    void req;
    const conn: DeviceConn = { socket, authed: false, deviceId: null, lastSeen: Date.now(), authTimer: null };
    conn.authTimer = setTimeout(() => {
      if (!conn.authed) {
        sendJson(socket as unknown as SocketLike, {
          type: 'auth.error',
          error: { code: 'AUTH_TIMEOUT', message: 'Authentication was not completed within 10 seconds.' },
        });
        try {
          socket.close(4001, 'auth timeout');
        } catch {
          // ignore
        }
      }
    }, 10_000);
    conn.authTimer.unref?.();

    socket.on('message', (data: RawData) => {
      try {
        this.onDeviceMessage(conn, data);
      } catch (err) {
        req_log('device_message_error', { device_id: conn.deviceId, error: String(err) });
        sendJson(socket as unknown as SocketLike, { type: 'error', error: { code: 'INTERNAL_ERROR', message: 'The relay could not process the message.' } });
      }
    });
    socket.on('close', () => this.onDeviceClose(conn));
    socket.on('error', () => {
      // 'close' follows; nothing else to do.
    });
    socket.on('pong', () => {
      conn.lastSeen = Date.now();
    });
  }

  private onDeviceMessage(conn: DeviceConn, data: RawData): void {
    conn.lastSeen = Date.now();
    let msg: Record<string, unknown>;
    try {
      const text = typeof data === 'string' ? data : data.toString('utf8');
      const parsed = JSON.parse(text) as unknown;
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('not an object');
      msg = parsed as Record<string, unknown>;
    } catch {
      sendJson(conn.socket as unknown as SocketLike, { type: 'error', error: { code: 'INVALID_JSON', message: 'Messages must be JSON objects.' } });
      return;
    }
    if (typeof msg.type !== 'string') {
      sendJson(conn.socket as unknown as SocketLike, { type: 'error', error: { code: 'INVALID_MESSAGE', message: 'Message is missing a string "type" field.' } });
      return;
    }
    if (isDuplicateFrame(conn.socket, msg.msg_id)) return;

    if (!conn.authed) {
      if (msg.type === 'auth') this.handleDeviceAuth(conn, msg);
      else {
        sendJson(conn.socket as unknown as SocketLike, { type: 'auth.error', error: { code: 'UNAUTHENTICATED', message: 'Send an auth message before anything else.' } });
        try {
          conn.socket.close(4001, 'unauthenticated');
        } catch {
          // ignore
        }
      }
      return;
    }

    const deviceId = conn.deviceId!;
    const socket = conn.socket as unknown as SocketLike;
    switch (msg.type) {
      case 'ping':
        sendJson(socket, { type: 'pong', ts: new Date().toISOString() });
        break;
      case 'device.hello':
        this.handleDeviceHello(deviceId, msg);
        break;
      case 'task.status':
        this.relay.tasks.applyDeviceStatus(deviceId, msg);
        break;
      case 'task.progress':
        this.relay.tasks.applyDeviceProgress(deviceId, msg);
        break;
      case 'task.result': {
        const ack = this.relay.tasks.applyDeviceResult(deviceId, msg);
        sendJson(socket, { type: 'task.result.ack', task_id: msg.task_id ?? null, ...ack });
        break;
      }
      case 'approval.request':
        this.relay.tasks.applyApprovalRequest(deviceId, msg);
        break;
      case 'approval.result':
        this.relay.tasks.applyApprovalResult(deviceId, msg);
        break;
      case 'pairing.decision':
        this.handlePairingDecision(conn, msg);
        break;
      case 'session.revoke':
        this.handleSessionRevokeMessage(deviceId, msg);
        break;
      case 'device.disconnect':
        this.handleDeviceDisconnectRequest(conn, msg);
        break;
      default:
        sendJson(socket, { type: 'error', error: { code: 'UNKNOWN_MESSAGE_TYPE', message: `Unsupported message type '${msg.type}'.` } });
    }
  }

  private handleDeviceAuth(conn: DeviceConn, msg: Record<string, unknown>): void {
    const socket = conn.socket as unknown as SocketLike;
    const deviceId = typeof msg.device_id === 'string' ? msg.device_id : '';
    const token = typeof msg.device_token === 'string' ? msg.device_token : '';
    const device = this.relay.store.state.devices[deviceId];
    const fail = (code: string, message: string): void => {
      sendJson(socket, { type: 'auth.error', error: { code, message } });
      try {
        conn.socket.close(4001, code);
      } catch {
        // ignore
      }
    };
    if (!device) return fail('UNKNOWN_DEVICE', 'This device is not registered with the relay. Register again to obtain a new device token.');
    if (!token || !safeEqual(device.device_token_hash, sha256Hex(token))) {
      return fail('INVALID_DEVICE_CREDENTIALS', 'The device token is not valid for this device.');
    }
    if (conn.authed) return;

    const previous = this.deviceConns.get(deviceId);
    if (previous && previous !== conn) {
      sendJson(previous.socket as unknown as SocketLike, { type: 'error', error: { code: 'REPLACED', message: 'A newer connection authenticated for this device.' } });
      try {
        previous.socket.close(4002, 'replaced');
      } catch {
        // ignore
      }
      this.deviceConns.delete(deviceId);
    }

    conn.authed = true;
    conn.deviceId = deviceId;
    if (conn.authTimer) clearTimeout(conn.authTimer);
    conn.authTimer = null;
    this.deviceConns.set(deviceId, conn);

    const now = new Date().toISOString();
    device.last_seen_at = now;
    device.connected_since = device.connected_since ?? now;
    sendJson(socket, {
      type: 'auth.ok',
      device_id: deviceId,
      heartbeat_interval_ms: this.relay.config.heartbeatIntervalMs,
      server_time: now,
    });
    this.relay.store.audit({ event: 'device.authenticated', actor: 'device', device_id: deviceId });
    this.relay.store.persist();
  }

  private handleDeviceHello(deviceId: string, msg: Record<string, unknown>): void {
    const device = this.relay.store.state.devices[deviceId];
    if (!device) return;
    const now = new Date().toISOString();
    if (typeof msg.name === 'string' && msg.name.trim()) device.name = msg.name.trim().slice(0, 64);
    if (typeof msg.agent_version === 'string') device.agent_version = msg.agent_version.slice(0, 32);
    if (typeof msg.os === 'string') device.os = msg.os.slice(0, 64);
    const workspace = msg.workspace as Record<string, unknown> | undefined;
    if (workspace && typeof workspace === 'object' && typeof workspace.name === 'string') {
      device.workspace = { name: workspace.name.slice(0, 128) };
    }
    device.tools = sanitizeTools(msg.tools);
    device.tools_reported_at = now;
    const permissions = sanitizePermissions(msg.permissions);
    if (permissions) device.permissions = permissions;
    device.last_seen_at = now;
    device.connected_since = device.connected_since ?? now;

    this.relay.store.audit({
      event: 'device.connected',
      actor: 'device',
      device_id: deviceId,
      detail: { workspace: device.workspace?.name ?? null, tools_count: device.tools.length },
    });
    this.relay.store.persist();

    this.emitToDeviceSessions(deviceId, {
      type: 'device.connected',
      device_id: deviceId,
      device_name: device.name,
      workspace: device.workspace,
      tools_count: device.tools.length,
      connected_at: device.connected_since,
      online: true,
    });
    this.relay.tasks.deliverPending(deviceId);
  }

  private onDeviceClose(conn: DeviceConn): void {
    if (conn.authTimer) clearTimeout(conn.authTimer);
    conn.authTimer = null;
    const deviceId = conn.deviceId;
    if (!deviceId) return;
    if (this.deviceConns.get(deviceId) !== conn) return;
    this.deviceConns.delete(deviceId);
    const now = new Date().toISOString();
    const device = this.relay.store.state.devices[deviceId];
    if (device) {
      device.last_seen_at = now;
      device.connected_since = null;
    }
    this.relay.store.audit({ event: 'device.disconnected', actor: 'device', device_id: deviceId });
    this.emitToDeviceSessions(deviceId, { type: 'device.disconnected', device_id: deviceId, online: false, last_seen_at: now });
    this.relay.store.persist();
  }

  // ------------------------------------------------------ pairing decisions

  private handlePairingDecision(conn: DeviceConn, msg: Record<string, unknown>): void {
    const socket = conn.socket as unknown as SocketLike;
    const deviceId = conn.deviceId!;
    const claimId = typeof msg.claim_id === 'string' ? msg.claim_id : '';
    const claim = this.relay.store.state.claims[claimId];
    if (!claim) {
      sendJson(socket, { type: 'pairing.result', claim_id: claimId, approved: false, error: { code: 'CLAIM_NOT_FOUND', message: 'Unknown pairing claim.' } });
      return;
    }
    if (claim.device_id !== deviceId) {
      sendJson(socket, { type: 'pairing.result', claim_id: claimId, approved: false, error: { code: 'FORBIDDEN_DEVICE', message: 'Claim belongs to another device.' } });
      return;
    }
    if (claim.status !== 'pending_approval') {
      sendJson(socket, { type: 'pairing.result', claim_id: claimId, approved: false, status: claim.status, error: { code: 'CLAIM_ALREADY_RESOLVED', message: `Claim is already ${claim.status}.` } });
      return;
    }
    const nowMs = Date.now();
    const now = new Date(nowMs).toISOString();
    if (nowMs > Date.parse(claim.expires_at)) {
      claim.status = 'expired';
      claim.resolved_at = now;
      this.relay.store.persist();
      sendJson(socket, { type: 'pairing.result', claim_id: claimId, approved: false, error: { code: 'CLAIM_EXPIRED', message: 'The pairing claim expired before it was approved.' } });
      return;
    }

    if (msg.approved === true) {
      const token = randomToken(32);
      const session: SessionRecord = {
        session_id: uuid(),
        device_id: deviceId,
        client_name: claim.client_name,
        token_hash: sha256Hex(token),
        created_at: now,
        expires_at: new Date(nowMs + this.relay.config.sessionTtlSeconds * 1000).toISOString(),
        revoked_at: null,
        last_used_at: null,
      };
      this.relay.store.state.sessions[session.session_id] = session;
      claim.status = 'approved';
      claim.resolved_at = now;
      claim.session_id = session.session_id;
      claim.access_token = token; // delivered exactly once on the next claim poll
      claim.delivered_at = null;

      this.relay.store.audit({
        event: 'pairing.approved',
        actor: 'device',
        device_id: deviceId,
        session_id: session.session_id,
        client_name: session.client_name,
      });
      this.relay.store.audit({
        event: 'session.created',
        actor: 'device',
        device_id: deviceId,
        session_id: session.session_id,
        client_name: session.client_name,
        detail: { expires_at: session.expires_at },
      });
      this.relay.store.persist();

      sendJson(socket, {
        type: 'pairing.result',
        claim_id: claimId,
        approved: true,
        session: { session_id: session.session_id, client_name: session.client_name, created_at: session.created_at, expires_at: session.expires_at },
      });
      sendJson(socket, {
        type: 'session.created',
        session_id: session.session_id,
        client_name: session.client_name,
        created_at: session.created_at,
        expires_at: session.expires_at,
      });
    } else {
      claim.status = 'rejected';
      claim.resolved_at = now;
      this.relay.store.audit({
        event: 'pairing.rejected',
        actor: 'device',
        device_id: deviceId,
        client_name: claim.client_name,
        detail: { claim_id: claimId },
      });
      this.relay.store.persist();
      sendJson(socket, { type: 'pairing.result', claim_id: claimId, approved: false });
    }
  }

  // ------------------------------------------------------ sessions / revoke

  revokeSession(session: SessionRecord, reason: string, actor: 'device' | 'session' | 'relay' = 'device'): boolean {
    if (session.revoked_at) return false;
    session.revoked_at = new Date().toISOString();
    this.relay.store.audit({
      event: 'session.revoked',
      actor,
      device_id: session.device_id,
      session_id: session.session_id,
      client_name: session.client_name,
      detail: { reason },
    });
    this.emitToSession(session.session_id, { type: 'session.revoked', session_id: session.session_id, reason });
    const set = this.aiSockets.get(session.session_id);
    if (set) {
      for (const conn of set) {
        try {
          conn.socket.close(4004, 'session revoked');
        } catch {
          // ignore
        }
      }
      this.aiSockets.delete(session.session_id);
    }
    this.relay.store.persist();
    return true;
  }

  /** Revoke sessions of a device (one or all). Returns the revoked session ids. */
  revokeSessionsForDevice(deviceId: string, opts: { sessionId?: string; reason: string; actor?: 'device' | 'relay' }): string[] {
    const revoked: string[] = [];
    for (const session of Object.values(this.relay.store.state.sessions)) {
      if (session.device_id !== deviceId) continue;
      if (opts.sessionId && session.session_id !== opts.sessionId) continue;
      if (this.revokeSession(session, opts.reason, opts.actor ?? 'device')) revoked.push(session.session_id);
    }
    return revoked;
  }

  private handleSessionRevokeMessage(deviceId: string, msg: Record<string, unknown>): void {
    const conn = this.deviceConns.get(deviceId);
    const socket = conn ? (conn.socket as unknown as SocketLike) : null;
    const all = msg.all === true || typeof msg.session_id !== 'string';
    const sessionId = typeof msg.session_id === 'string' ? msg.session_id : undefined;
    if (!all && sessionId) {
      const session = this.relay.store.state.sessions[sessionId];
      if (!session || session.device_id !== deviceId) {
        if (socket) sendJson(socket, { type: 'error', error: { code: 'SESSION_NOT_FOUND', message: 'Session not found for this device.' } });
        return;
      }
    }
    const ids = this.revokeSessionsForDevice(deviceId, { sessionId: all ? undefined : sessionId, reason: typeof msg.reason === 'string' ? msg.reason.slice(0, 120) : 'revoked_by_device' });
    this.notifySessionsRevoked(deviceId, ids, 'revoked_by_device');
  }

  notifySessionsRevoked(deviceId: string, sessionIds: string[], reason: string): void {
    if (sessionIds.length === 0) return;
    const conn = this.deviceConns.get(deviceId);
    if (conn) sendJson(conn.socket as unknown as SocketLike, { type: 'session.revoked', session_ids: sessionIds, reason });
  }

  private handleDeviceDisconnectRequest(conn: DeviceConn, msg: Record<string, unknown>): void {
    const deviceId = conn.deviceId!;
    const revoke = msg.revoke_sessions !== false;
    const ids = revoke ? this.revokeSessionsForDevice(deviceId, { reason: 'device_disconnected' }) : [];
    this.relay.store.audit({ event: 'device.disconnect_requested', actor: 'device', device_id: deviceId, detail: { revoked_sessions: ids.length } });
    this.relay.store.persist();
    sendJson(conn.socket as unknown as SocketLike, { type: 'device.disconnect.ack', revoked_session_ids: ids });
    try {
      conn.socket.close(1000, 'device disconnect');
    } catch {
      // ignore
    }
  }

  /** Server-initiated disconnect used by the REST endpoint and tests. */
  disconnectDevice(deviceId: string, opts: { revokeSessions: boolean }): { was_online: boolean; revoked_session_ids: string[] } {
    const conn = this.deviceConns.get(deviceId);
    const wasOnline = this.isOnline(deviceId);
    const revoked = opts.revokeSessions ? this.revokeSessionsForDevice(deviceId, { reason: 'disconnected_by_device', actor: 'device' }) : [];
    if (conn) {
      sendJson(conn.socket as unknown as SocketLike, { type: 'device.disconnect.ack', revoked_session_ids: revoked });
      try {
        conn.socket.close(1000, 'disconnected');
      } catch {
        // ignore
      }
    }
    return { was_online: wasOnline, revoked_session_ids: revoked };
  }

  // ------------------------------------------------------------ AI socket

  handleAiSocket(socket: WebSocket, req: { headers: Record<string, unknown> }): void {
    const conn: AiConn = { socket, sessionId: null, authed: false, authTimer: null };
    conn.authTimer = setTimeout(() => {
      if (!conn.authed) {
        sendJson(socket as unknown as SocketLike, { type: 'auth.error', error: { code: 'AUTH_TIMEOUT', message: 'Authentication was not completed within 10 seconds.' } });
        try {
          socket.close(4001, 'auth timeout');
        } catch {
          // ignore
        }
      }
    }, 10_000);
    conn.authTimer.unref?.();

    socket.on('message', (data: RawData) => {
      try {
        this.onAiMessage(conn, data);
      } catch (err) {
        req_log('ai_message_error', { session_id: conn.sessionId, error: String(err) });
      }
    });
    socket.on('close', () => {
      if (conn.authTimer) clearTimeout(conn.authTimer);
      if (conn.sessionId) {
        const set = this.aiSockets.get(conn.sessionId);
        if (set) {
          set.delete(conn);
          if (set.size === 0) this.aiSockets.delete(conn.sessionId);
        }
      }
    });
    socket.on('error', () => {
      // close follows
    });

    const headerToken = bearerFromHeaders(req.headers);
    if (headerToken) this.authenticateAi(conn, headerToken);
  }

  private onAiMessage(conn: AiConn, data: RawData): void {
    let msg: Record<string, unknown>;
    try {
      const text = typeof data === 'string' ? data : data.toString('utf8');
      const parsed = JSON.parse(text) as unknown;
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('not an object');
      msg = parsed as Record<string, unknown>;
    } catch {
      this.aiError(conn, 'INVALID_JSON', 'Messages must be JSON objects.');
      return;
    }
    const socket = conn.socket as unknown as SocketLike;
    if (!conn.authed) {
      if (msg.type === 'auth' && typeof msg.token === 'string') {
        this.authenticateAi(conn, msg.token);
      } else {
        sendJson(socket, { type: 'auth.error', error: { code: 'UNAUTHENTICATED', message: 'Send {"type":"auth","token":"<access_token>"} first.' } });
        try {
          conn.socket.close(4001, 'unauthenticated');
        } catch {
          // ignore
        }
      }
      return;
    }
    if (msg.type === 'ping') {
      sendJson(socket, { type: 'pong', ts: new Date().toISOString() });
      return;
    }
    this.aiError(conn, 'UNKNOWN_MESSAGE_TYPE', `Unsupported message type '${String(msg.type)}'. AI clients receive events; they do not send commands over this socket.`);
  }

  private aiError(conn: AiConn, code: string, message: string): void {
    sendJson(conn.socket as unknown as SocketLike, { type: 'error', error: { code, message } });
  }

  private authenticateAi(conn: AiConn, token: string): void {
    if (conn.authed) return;
    const socket = conn.socket as unknown as SocketLike;
    const fail = (code: string, message: string): void => {
      sendJson(socket, { type: 'auth.error', error: { code, message } });
      try {
        conn.socket.close(4001, code);
      } catch {
        // ignore
      }
    };
    const hash = sha256Hex(token);
    let session: SessionRecord | null = null;
    for (const candidate of Object.values(this.relay.store.state.sessions)) {
      if (safeEqual(candidate.token_hash, hash)) {
        session = candidate;
        break;
      }
    }
    if (!session) return fail('INVALID_TOKEN', 'The access token is not recognised.');
    if (session.revoked_at) return fail('SESSION_REVOKED', 'This session has been revoked.');
    if (Date.parse(session.expires_at) <= Date.now()) return fail('SESSION_EXPIRED', 'This session has expired.');

    conn.authed = true;
    conn.sessionId = session.session_id;
    if (conn.authTimer) clearTimeout(conn.authTimer);
    conn.authTimer = null;
    session.last_used_at = new Date().toISOString();

    let set = this.aiSockets.get(session.session_id);
    if (!set) {
      set = new Set();
      this.aiSockets.set(session.session_id, set);
    }
    set.add(conn);

    const device: DeviceRecord | undefined = this.relay.store.state.devices[session.device_id];
    const online = this.isOnline(session.device_id);
    sendJson(socket, {
      type: 'hello',
      session_id: session.session_id,
      device_id: session.device_id,
      client_name: session.client_name,
      expires_at: session.expires_at,
      device_online: online,
      server_time: new Date().toISOString(),
    });
    sendJson(socket, {
      type: online ? 'device.connected' : 'device.disconnected',
      device_id: session.device_id,
      device_name: device?.name ?? null,
      workspace: device?.workspace ?? null,
      tools_count: device?.tools.length ?? 0,
      online,
      last_seen_at: device?.last_seen_at ?? null,
    });
  }
}

function req_log(event: string, fields: Record<string, unknown>): void {
  console.error(JSON.stringify({ level: 'error', event, ...fields, ts: new Date().toISOString() }));
}
