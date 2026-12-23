import { createHash, randomBytes, randomUUID } from 'node:crypto';

const NativeWebSocket = globalThis.WebSocket;
const WS_OPEN = 1;
import { createApp, type BuiltApp } from '../../server/src/app.js';
import type { RelayConfig } from '../../server/src/config.js';

export function testConfig(overrides: Partial<RelayConfig> = {}): Partial<RelayConfig> {
  return {
    port: 0,
    host: '127.0.0.1',
    dataFile: null,
    logLevel: 'silent',
    ...overrides,
    limits: {
      registrationPerHour: 1000,
      pairingSessionPerMinute: 1000,
      claimPerWindow: 1000,
      claimWindowMs: 60_000,
      publicPerMinute: 1_000_000,
      sessionPerMinute: 1_000_000,
      devicePerMinute: 1_000_000,
      ...(overrides.limits ?? {}),
    },
  };
}

export interface TestServer extends BuiltApp {
  base: string;
  wsBase: string;
  close: () => Promise<void>;
}

export async function startServer(overrides: Partial<RelayConfig> = {}): Promise<TestServer> {
  const built = await createApp({ config: testConfig(overrides) });
  await built.app.listen({ port: 0, host: '127.0.0.1' });
  const address = built.app.server.address();
  const port = typeof address === 'object' && address ? address.port : 0;
  const base = `http://127.0.0.1:${port}`;
  return {
    ...built,
    base,
    wsBase: `ws://127.0.0.1:${port}`,
    close: async () => {
      await built.app.close();
    },
  };
}

export interface ApiResponse {
  status: number;
  body: any;
  headers: Headers;
}

export async function api(
  base: string,
  method: string,
  path: string,
  opts: { token?: string; body?: unknown; rawBody?: string; headers?: Record<string, string> } = {},
): Promise<ApiResponse> {
  const headers: Record<string, string> = { ...(opts.headers ?? {}) };
  if (opts.token) headers.Authorization = `Bearer ${opts.token}`;
  let body: string | undefined;
  if (opts.rawBody !== undefined) {
    body = opts.rawBody;
    headers['Content-Type'] = headers['Content-Type'] ?? 'application/json';
  } else if (opts.body !== undefined) {
    body = JSON.stringify(opts.body);
    headers['Content-Type'] = 'application/json';
  }
  const res = await fetch(base + path, { method, headers, body });
  const text = await res.text();
  let parsed: any = null;
  try {
    parsed = text ? JSON.parse(text) : null;
  } catch {
    parsed = text;
  }
  return { status: res.status, body: parsed, headers: res.headers };
}

export function sha256Hex(value: string): string {
  return createHash('sha256').update(value, 'utf8').digest('hex');
}

interface Waiter {
  pred: (m: any) => boolean;
  resolve: (m: any) => void;
  reject: (err: Error) => void;
  timer: NodeJS.Timeout;
}

let msgSeq = 0;
export function nextMsgId(): string {
  msgSeq += 1;
  return `t-${process.pid}-${Date.now()}-${msgSeq}`;
}

/** Minimal simulated Windows device that speaks the real WebSocket protocol. */
export class DeviceSim {
  readonly base: string;
  readonly wsBase: string;
  deviceId = randomUUID();
  deviceName = 'Test Device';
  enrollmentKey = randomBytes(32).toString('base64url');
  deviceToken = '';
  ws: any = null;
  inbox: any[] = [];
  waiters: Waiter[] = [];
  handlers: Record<string, (msg: any) => void> = {};
  closed: Promise<{ code: number; reason: string }> | null = null;
  closedInfo: { code: number; reason: string } | null = null;

  constructor(server: { base: string; wsBase: string }) {
    this.base = server.base;
    this.wsBase = server.wsBase;
  }

  enrollmentHash(): string {
    return sha256Hex('omnibridge-enrollment-v1:' + this.enrollmentKey);
  }

  async register(): Promise<ApiResponse> {
    const res = await api(this.base, 'POST', '/v1/devices/register', {
      body: {
        device_id: this.deviceId,
        name: this.deviceName,
        os: 'Windows 11',
        agent_version: '1.0.0',
        enrollment_hash: this.enrollmentHash(),
      },
    });
    if (res.status === 201 || res.status === 200) this.deviceToken = res.body.device_token;
    return res;
  }

  async connect(opts: { auth?: boolean; hello?: boolean; token?: string } = {}): Promise<void> {
    const ws: any = new NativeWebSocket(`${this.wsBase}/ws/device`);
    this.ws = ws;
    this.closed = new Promise((resolve) => {
      ws.addEventListener('close', (ev: any) => {
        this.closedInfo = { code: ev.code, reason: String(ev.reason ?? '') };
        resolve(this.closedInfo);
      });
    });
    await new Promise<void>((resolve, reject) => {
      ws.addEventListener('open', () => resolve(), { once: true });
      ws.addEventListener('error', (ev: any) => reject(new Error(`websocket error: ${String(ev?.message ?? 'unknown')}`)), { once: true });
    });
    ws.addEventListener('message', (ev: any) => {
      let msg: any;
      try {
        const raw = typeof ev.data === 'string' ? ev.data : Buffer.from(ev.data).toString('utf8');
        msg = JSON.parse(raw);
      } catch {
        return;
      }
      const handler = this.handlers[msg.type];
      if (handler) {
        try {
          handler(msg);
        } catch {
          // ignore handler errors in sim
        }
      }
      const idx = this.waiters.findIndex((w) => w.pred(msg));
      if (idx >= 0) {
        const [w] = this.waiters.splice(idx, 1);
        if (w) {
          clearTimeout(w.timer);
          w.resolve(msg);
        }
        return;
      }
      this.inbox.push(msg);
    });
    if (opts.auth !== false) {
      this.send({ type: 'auth', device_id: this.deviceId, device_token: opts.token ?? this.deviceToken });
      const ok = await this.waitFor((m) => m.type === 'auth.ok');
      if (!ok) throw new Error('auth failed');
      if (opts.hello !== false) await this.hello();
    }
  }

  async hello(tools: unknown[] = []): Promise<void> {
    this.send({
      type: 'device.hello',
      name: this.deviceName,
      agent_version: '1.0.0',
      os: 'Windows 11',
      workspace: { name: 'test-workspace' },
      permissions: {
        file_read: { enabled: true, level: 1 },
        file_edit: { enabled: true, level: 2 },
        system_config: { enabled: false, level: 3 },
      },
      tools,
    });
  }

  send(msg: Record<string, unknown>): void {
    if (!this.ws || this.ws.readyState !== WS_OPEN) throw new Error('device socket not open');
    this.ws.send(JSON.stringify({ msg_id: nextMsgId(), ...msg }));
  }

  waitFor(pred: (m: any) => boolean, timeoutMs = 4000): Promise<any> {
    const idx = this.inbox.findIndex(pred);
    if (idx >= 0) {
      const [msg] = this.inbox.splice(idx, 1);
      return Promise.resolve(msg);
    }
    return new Promise((resolve, reject) => {
      const waiter: Waiter = {
        pred,
        resolve,
        reject,
        timer: setTimeout(() => {
          const i = this.waiters.indexOf(waiter);
          if (i >= 0) this.waiters.splice(i, 1);
          reject(new Error(`DeviceSim.waitFor timeout (${timeoutMs}ms); inbox=${JSON.stringify(this.inbox.map((m) => m.type))}`));
        }, timeoutMs),
      };
      this.waiters.push(waiter);
    });
  }

  tryNext(pred: (m: any) => boolean): any | null {
    const idx = this.inbox.findIndex(pred);
    if (idx < 0) return null;
    const [msg] = this.inbox.splice(idx, 1);
    return msg ?? null;
  }

  async close(): Promise<void> {
    if (this.ws && this.ws.readyState === WS_OPEN) {
      this.ws.close();
      await this.closed;
    }
  }
}

export interface PairedSession {
  accessToken: string;
  sessionId: string;
  claimId: string;
  code: string;
  device: DeviceSim;
}

/** Full pairing handshake against a DeviceSim that approves the claim. */
export async function pairDevice(
  server: { base: string },
  device: DeviceSim,
  clientName = 'test-ai',
): Promise<PairedSession> {
  const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
  if (ps.status !== 201) throw new Error(`pairing session failed: ${ps.status} ${JSON.stringify(ps.body)}`);
  const code = ps.body.code as string;
  const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code, client_name: clientName } });
  if (claim.status !== 202) throw new Error(`claim failed: ${claim.status} ${JSON.stringify(claim.body)}`);
  const request = await device.waitFor((m) => m.type === 'pairing.request' && m.claim_id === claim.body.claim_id);
  device.send({ type: 'pairing.decision', claim_id: request.claim_id, approved: true });
  await device.waitFor((m) => m.type === 'session.created');
  const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${claim.body.claim_secret}`);
  if (!poll.body?.access_token) throw new Error(`claim poll failed: ${poll.status} ${JSON.stringify(poll.body)}`);
  return { accessToken: poll.body.access_token, sessionId: poll.body.session_id, claimId: claim.body.claim_id, code, device };
}

export async function setupPaired(): Promise<{ server: TestServer; relay: TestServer['relay']; device: DeviceSim; session: PairedSession; closeAll: () => Promise<void> }> {
  const server = await startServer();
  const device = new DeviceSim(server);
  const reg = await device.register();
  if (reg.status !== 201) throw new Error(`register failed: ${reg.status}`);
  await device.connect();
  const session = await pairDevice(server, device, 'test-ai');
  return {
    server,
    relay: server.relay,
    device,
    session,
    closeAll: async () => {
      await device.close().catch(() => undefined);
      await server.close();
    },
  };
}

export const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function waitUntil<T>(fn: () => Promise<T | null | undefined | false> | T | null | undefined | false, timeoutMs = 5000, intervalMs = 50): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last: unknown = null;
  while (Date.now() < deadline) {
    try {
      const value = await fn();
      if (value) return value as T;
    } catch (err) {
      last = err;
    }
    await sleep(intervalMs);
  }
  throw new Error(`waitUntil timed out after ${timeoutMs}ms${last ? `: ${String(last)}` : ''}`);
}
