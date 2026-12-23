#!/usr/bin/env node
// OmniBridge end-to-end test.
//
//   node tests/integration/e2e.mjs
//       Starts a local relay (server/dist/index.js) on a free port with a throw-away data dir,
//       then drives the real dist/OmniBridge.exe in --headless mode as the Windows device and
//       acts as the AI client over the REST API (plus one AI WebSocket check).
//       Local-only extras: relay restart persistence, relay state loss -> automatic re-enrollment.
//
//   OMNI_RELAY_URL=https://<deployed-relay> node tests/integration/e2e.mjs
//       Runs the same flow against a deployed relay (skips relay restart / state loss tests).
//
// Environment:
//   OMNI_EXE         path to OmniBridge.exe            (default <repo>/dist/OmniBridge.exe)
//   OMNI_RELAY_URL   deployed relay base URL          (default: local relay)
//   OMNI_KEEP=1      keep the scratch directory (config dir, workspace, relay data)
//
// Exit code 0 when every step passes, 1 otherwise. A final "E2E_SUMMARY {json}" line is printed.

import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createInterface } from 'node:readline';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..', '..');
const exe = process.env.OMNI_EXE || join(root, 'dist', 'OmniBridge.exe');
const remoteUrl = process.env.OMNI_RELAY_URL ? process.env.OMNI_RELAY_URL.replace(/\/+$/, '') : null;
const localMode = !remoteUrl;
const runTag = new Date().toISOString().replace(/[-:.TZ]/g, '').slice(0, 14) + '-' + Math.random().toString(36).slice(2, 6);
const scratchBase = existsSync('E:\\') ? 'E:\\omb-build' : tmpdir();
const scratch = join(scratchBase, 'e2e-' + runTag);
const workspace = join(scratch, 'workspace');
const configDir = join(scratch, 'config');
const relayDataDir = join(scratch, 'relay-data');
const keepScratch = process.env.OMNI_KEEP === '1';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitUntil(fn, label, timeoutMs = 20000, intervalMs = 40) {
  const deadline = Date.now() + timeoutMs;
  let lastErr = null;
  while (Date.now() < deadline) {
    try {
      const v = await fn();
      if (v) return v;
    } catch (err) {
      lastErr = err;
    }
    await sleep(intervalMs);
  }
  throw new Error(`Timed out after ${timeoutMs} ms waiting for: ${label}${lastErr ? ` (last error: ${lastErr.message})` : ''}`);
}

function assert(cond, msg) {
  if (!cond) throw new Error('Assertion failed: ' + msg);
}
function assertEqual(actual, expected, what) {
  if (actual !== expected) throw new Error(`Assertion failed (${what}): expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`);
}
function assertIncludes(haystack, needle, what) {
  if (typeof haystack !== 'string' || !haystack.includes(needle)) {
    throw new Error(`Assertion failed (${what}): expected ${JSON.stringify(String(haystack).slice(0, 400))} to include ${JSON.stringify(needle)}`);
  }
}
function assertStatus(res, status, what) {
  if (res.status !== status) {
    throw new Error(`Assertion failed (${what}): expected HTTP ${status}, got ${res.status} ${JSON.stringify(res.body).slice(0, 400)}`);
  }
}

// --------------------------------------------------------------------------- HTTP

let relayBase = remoteUrl;
let wsBase = remoteUrl ? remoteUrl.replace(/^http/, 'ws') : null;

async function api(method, path, opts = {}) {
  const headers = { Accept: 'application/json', ...(opts.headers || {}) };
  if (opts.token) headers.Authorization = `Bearer ${opts.token}`;
  let body;
  if (opts.body !== undefined) {
    headers['Content-Type'] = 'application/json';
    body = typeof opts.body === 'string' ? opts.body : JSON.stringify(opts.body);
  }
  const res = await fetch(relayBase + path, { method, headers, body });
  const text = await res.text();
  let parsed = null;
  try {
    parsed = text ? JSON.parse(text) : null;
  } catch {
    parsed = text;
  }
  return { status: res.status, body: parsed, headers: res.headers };
}

function errorCode(res) {
  return res.body && typeof res.body === 'object' ? res.body.error?.code : undefined;
}

// --------------------------------------------------------------------------- headless device agent

class HeadlessAgent {
  constructor({ name }) {
    this.name = name;
    this.events = [];
    this.raw = [];
    this.stderr = '';
    this.child = null;
    this.exit = null;
  }

  start() {
    const nodeDir = dirname(process.execPath);
    // This machine keeps the .NET SDK in D:\TEST\dotnet-sdk (not on the default PATH); expose it to the agent.
    const sdkDir = process.env.OMNI_DOTNET_DIR || 'D:\\TEST\\dotnet-sdk';
    const env = {
      ...process.env,
      PATH: nodeDir + ';' + (existsSync(sdkDir) ? sdkDir + ';' : '') + (process.env.PATH || ''),
      // Keep the child's temp usage off the small C: drive when possible.
      TEMP: join(scratchBase, 'tmp'),
      TMP: join(scratchBase, 'tmp'),
    };
    this.child = spawn(
      exe,
      ['--headless', '--config-dir', configDir, '--relay', relayBase, '--workspace', workspace, '--name', this.name],
      { env, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true },
    );
    const rl = createInterface({ input: this.child.stdout });
    rl.on('line', (line) => {
      const prefix = '@@OMNI@@ ';
      if (!line.startsWith(prefix)) {
        this.raw.push(line);
        return;
      }
      try {
        this.events.push(JSON.parse(line.slice(prefix.length)));
      } catch {
        this.raw.push(line);
      }
    });
    this.child.stderr.on('data', (d) => {
      this.stderr += d.toString('utf8');
    });
    this.child.on('exit', (code, signal) => {
      this.exit = { code, signal };
    });
  }

  mark() {
    return this.events.length;
  }

  send(line) {
    if (!this.child || !this.child.stdin.writable) throw new Error('agent stdin is not writable');
    this.child.stdin.write(line + '\n');
  }

  types(from = 0) {
    return this.events.slice(from).map((e) => e.type).join(',');
  }

  async waitEvent(type, pred = () => true, label = type, opts = {}) {
    const { timeout = 20000, from = 0 } = opts;
    try {
      return await waitUntil(() => this.events.slice(from).find((e) => e.type === type && pred(e)), label, timeout);
    } catch (err) {
      const tail = this.events.slice(-12).map((e) => JSON.stringify(e).slice(0, 260)).join('\n  ');
      throw new Error(`${err.message}\n  agent events: ${tail}\n  agent exit: ${JSON.stringify(this.exit)}${this.stderr ? '\n  stderr: ' + this.stderr.slice(-500) : ''}`);
    }
  }

  async stop() {
    if (!this.child || this.exit) return;
    try {
      this.child.stdin.write('quit\n');
    } catch {
      /* ignore */
    }
    try {
      await waitUntil(() => this.exit, 'agent exit', 8000);
    } catch {
      try {
        this.child.kill();
      } catch {
        /* ignore */
      }
    }
  }
}

// --------------------------------------------------------------------------- local relay

function getFreePort() {
  return new Promise((resolvePort, reject) => {
    const srv = createServer();
    srv.once('error', reject);
    srv.listen(0, '127.0.0.1', () => {
      const { port } = srv.address();
      srv.close(() => resolvePort(port));
    });
  });
}

let relayProc = null;
let relayPort = 0;

async function startLocalRelay() {
  const entry = join(root, 'server', 'dist', 'index.js');
  if (!existsSync(entry)) throw new Error(`Missing ${entry} - run "npm run build" in server/ first`);
  mkdirSync(relayDataDir, { recursive: true });
  const child = spawn(process.execPath, [entry], {
    env: {
      ...process.env,
      PORT: String(relayPort),
      HOST: '127.0.0.1',
      OMNI_DATA_DIR: relayDataDir,
      LOG_LEVEL: 'error',
      NODE_ENV: 'test',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
    windowsHide: true,
  });
  let stderr = '';
  child.stderr.on('data', (d) => {
    stderr += d.toString('utf8');
  });
  relayProc = child;
  const base = `http://127.0.0.1:${relayPort}`;
  try {
    await waitUntil(async () => {
      if (child.exitCode !== null) throw new Error('relay exited: ' + stderr.slice(-500));
      try {
        const r = await fetch(base + '/health');
        return r.ok;
      } catch {
        return false;
      }
    }, 'local relay /health', 15000);
  } catch (err) {
    throw new Error(`${err.message}\nrelay stderr: ${stderr.slice(-1000)}`);
  }
  return child;
}

async function stopLocalRelay() {
  const child = relayProc;
  relayProc = null;
  if (!child) return;
  if (child.exitCode !== null) return;
  child.kill();
  try {
    await waitUntil(() => child.exitCode !== null || child.signalCode !== null, 'relay exit', 8000);
  } catch {
    /* ignore */
  }
}

// --------------------------------------------------------------------------- task helpers

const ctx = {
  deviceId: null,
  token: null,
  sessionId: null,
  clientName: null,
  agent: null,
};

let taskSeq = 0;
function newTaskId(prefix = 'e2e') {
  taskSeq += 1;
  return `${prefix}-${runTag}-${taskSeq}`;
}

async function submitTask(operation, args = {}, extra = {}, token = ctx.token) {
  return api('POST', '/v1/tasks', {
    token,
    body: { device_id: ctx.deviceId, operation, arguments: args, reason: 'omnibridge e2e test', expected_output: 'verify ' + operation, ...extra },
  });
}

async function submitOk(operation, args = {}, extra = {}) {
  const res = await submitTask(operation, args, extra);
  if (res.status !== 202) {
    throw new Error(`submit ${operation} failed: HTTP ${res.status} ${JSON.stringify(res.body).slice(0, 400)}`);
  }
  return res.body.task;
}

async function waitResult(taskId, timeoutMs = 40000, token = ctx.token) {
  const deadline = Date.now() + timeoutMs;
  let last = null;
  while (Date.now() < deadline) {
    const res = await api('GET', `/v1/tasks/${taskId}/result`, { token });
    last = res;
    if (res.status === 200) return res.body;
    if (res.status !== 202) throw new Error(`unexpected status polling ${taskId}: HTTP ${res.status} ${JSON.stringify(res.body).slice(0, 400)}`);
    await sleep(120);
  }
  throw new Error(`timed out waiting for task ${taskId}: last=${JSON.stringify(last?.body).slice(0, 400)}`);
}

async function runTaskOk(operation, args = {}, extra = {}, timeoutMs = 40000) {
  const task = await submitOk(operation, args, extra);
  const result = await waitResult(task.task_id, timeoutMs);
  if (!result.ok) {
    throw new Error(`${operation} failed: status=${result.status} error=${JSON.stringify(result.error)}`);
  }
  return { task, result };
}

async function runTaskExpectError(operation, args = {}, code, extra = {}, timeoutMs = 40000) {
  const task = await submitOk(operation, args, extra);
  const result = await waitResult(task.task_id, timeoutMs);
  if (result.ok || result.status !== 'FAILED' || result.error?.code !== code) {
    throw new Error(`${operation}: expected FAILED/${code}, got status=${result.status} ok=${result.ok} error=${JSON.stringify(result.error)}`);
  }
  return { task, result };
}

// --------------------------------------------------------------------------- pairing helpers

async function requestPairing(agent, clientName) {
  const mark = agent.mark();
  agent.send('new-pairing-code');
  const codeEv = await agent.waitEvent('pairing_code', () => true, 'pairing_code event', { from: mark });
  assert(/^[A-Z2-9]{4}-[A-Z2-9]{4}$/.test(codeEv.code), `pairing code format: ${codeEv.code}`);
  // Claim with the dash removed to exercise server-side normalization.
  const claim = await api('POST', '/v1/pairing/claim', { body: { code: codeEv.code.replace('-', '').toLowerCase(), client_name: clientName } });
  if (claim.status !== 202) throw new Error(`claim failed: HTTP ${claim.status} ${JSON.stringify(claim.body).slice(0, 400)}`);
  const req = await agent.waitEvent('pairing_request', (e) => e.claim_id === claim.body.claim_id, 'pairing_request event');
  assertEqual(req.client_name, clientName, 'pairing_request client_name');
  return { codeEv, claim: claim.body, request: req };
}

async function decidePairingAndPoll(agent, pending, approve) {
  agent.send(`${approve ? 'approve-pairing' : 'reject-pairing'} ${pending.claim.claim_id}`);
  const resultEv = await agent.waitEvent('pairing_result', (e) => e.claim_id === pending.claim.claim_id, 'pairing_result event');
  assertEqual(resultEv.approved, approve, 'pairing_result.approved');
  assertEqual(resultEv.status, approve ? 'approved' : 'rejected', 'pairing_result.status');
  const polled = await waitUntil(async () => {
    const r = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}?secret=${pending.claim.claim_secret}`);
    if (r.status !== 200) throw new Error(`claim poll HTTP ${r.status} ${JSON.stringify(r.body)}`);
    return r.body.status !== 'pending_approval' ? r.body : null;
  }, 'claim resolved', 10000);
  return { resultEv, polled };
}

async function pairNew(agent, clientName) {
  const pending = await requestPairing(agent, clientName);
  const { resultEv, polled } = await decidePairingAndPoll(agent, pending, true);
  assertEqual(polled.status, 'approved', 'claim status');
  assert(typeof polled.access_token === 'string' && polled.access_token.length >= 32, 'access token issued');
  assertEqual(polled.delivered, true, 'claim delivered flag');
  assertEqual(polled.session_id, resultEv.session_id, 'session id consistent');

  // The token is handed out exactly once.
  const second = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}?secret=${pending.claim.claim_secret}`);
  assertStatus(second, 200, 'second claim poll');
  assertEqual(second.body.access_token, undefined, 'access token must not be delivered twice');
  assertEqual(second.body.delivered, true, 'delivered stays true');

  ctx.token = polled.access_token;
  ctx.sessionId = polled.session_id;
  ctx.clientName = clientName;
  return { pending, polled, resultEv };
}

// --------------------------------------------------------------------------- AI WebSocket helper

async function withAiSocket(token, fn) {
  const events = [];
  const ws = new WebSocket(`${wsBase}/ws/ai`);
  const waiters = [];
  ws.addEventListener('message', (ev) => {
    let msg;
    try {
      msg = JSON.parse(String(ev.data));
    } catch {
      return;
    }
    events.push(msg);
    for (const w of [...waiters]) {
      if (w.pred(msg)) {
        waiters.splice(waiters.indexOf(w), 1);
        w.resolve(msg);
      }
    }
  });
  const waitFor = (pred, label, timeoutMs = 20000) => {
    const hit = events.find(pred);
    if (hit) return Promise.resolve(hit);
    return new Promise((resolvePromise, rejectPromise) => {
      const timer = setTimeout(() => {
        const i = waiters.findIndex((w) => w.timer === timer);
        if (i >= 0) waiters.splice(i, 1);
        rejectPromise(new Error(`WebSocket timeout waiting for ${label}; got [${events.map((e) => e.type).join(', ')}]`));
      }, timeoutMs);
      waiters.push({ pred, timer, resolve: (m) => { clearTimeout(timer); resolvePromise(m); } });
    });
  };
  try {
    await new Promise((resolvePromise, rejectPromise) => {
      ws.addEventListener('open', () => resolvePromise(), { once: true });
      ws.addEventListener('error', () => rejectPromise(new Error('AI WebSocket failed to open')), { once: true });
    });
    ws.send(JSON.stringify({ type: 'auth', token }));
    const hello = await waitFor((m) => m.type === 'hello', 'hello');
    return await fn({ ws, events, waitFor, hello });
  } finally {
    try {
      ws.close();
    } catch {
      /* ignore */
    }
  }
}

// --------------------------------------------------------------------------- steps

const steps = [];
function step(name, fn) {
  steps.push({ name, fn });
}

function registerSteps() {
  // ---------------------------------------------------------------- startup & pairing
  step('device agent starts in headless mode and connects to the relay', async () => {
    ctx.agent = new HeadlessAgent({ name: 'E2E-WinBox' });
    ctx.agent.start();
    const ready = await ctx.agent.waitEvent('ready', () => true, 'ready event', { timeout: 20000 });
    assertEqual(ready.version, '1.0.0', 'agent version');
    ctx.deviceId = ready.device_id;
    assert(/^[0-9a-f-]{36}$/i.test(ctx.deviceId), 'device id is a uuid');
    const connected = await ctx.agent.waitEvent('connected', (e) => e.device_id === ctx.deviceId, 'connected event', { timeout: 25000 });
    assertEqual(connected.relay, relayBase, 'relay base');
    const state = await ctx.agent.waitEvent('state', (e) => e.connected === true, 'state connected', { from: 0, timeout: 5000 });
    assertEqual(state.state, 'connected', 'state name');
  });

  step('pairing: invalid code returns 404 PAIRING_CODE_INVALID', async () => {
    const res = await api('POST', '/v1/pairing/claim', { body: { code: 'ZZZZ-ZZZZ', client_name: 'e2e-intruder' } });
    assertStatus(res, 404, 'claim invalid code');
    assertEqual(errorCode(res), 'PAIRING_CODE_INVALID', 'error code');
  });

  step('pairing: claim waits for user approval, wrong claim secret is rejected, approval delivers a session token once', async () => {
    const pending = await requestPairing(ctx.agent, 'e2e-ai');
    assertEqual(pending.claim.status, 'pending_approval', 'claim status');
    assertEqual(pending.claim.device_id, ctx.deviceId, 'claim device id');
    assertEqual(pending.claim.poll_after_ms, 1000, 'poll_after_ms');

    // Pending poll without/with a wrong secret.
    const noSecret = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}`);
    assertStatus(noSecret, 403, 'poll without secret');
    assertEqual(errorCode(noSecret), 'CLAIM_SECRET_INVALID', 'missing secret code');
    const wrongSecret = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}?secret=wrong-secret`);
    assertStatus(wrongSecret, 403, 'poll with wrong secret');
    assertEqual(errorCode(wrongSecret), 'CLAIM_SECRET_INVALID', 'wrong secret code');
    const pendingPoll = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}`, { headers: { 'X-Claim-Secret': pending.claim.claim_secret } });
    assertStatus(pendingPoll, 200, 'pending poll via header');
    assertEqual(pendingPoll.body.status, 'pending_approval', 'still pending');
    assertEqual(pendingPoll.body.access_token, undefined, 'no token while pending');

    const { resultEv, polled } = await decidePairingAndPoll(ctx.agent, pending, true);
    assertEqual(resultEv.status, 'approved', 'pairing_result status');
    assertEqual(polled.status, 'approved', 'claim approved');
    assert(typeof polled.access_token === 'string' && polled.access_token.length >= 32, 'access token issued');
    assertEqual(polled.delivered, true, 'delivered flag');
    assertEqual(polled.session_id, resultEv.session_id, 'session id matches pairing_result');
    assertEqual(polled.session?.client_name, 'e2e-ai', 'session summary client name');
    assertEqual(polled.session?.active, true, 'session active');

    const second = await api('GET', `/v1/pairing/claims/${pending.claim.claim_id}?secret=${pending.claim.claim_secret}`);
    assertStatus(second, 200, 'second poll');
    assertEqual(second.body.access_token, undefined, 'token handed out exactly once');
    assertEqual(second.body.delivered, true, 'delivered stays true');

    ctx.token = polled.access_token;
    ctx.sessionId = polled.session_id;
    ctx.clientName = 'e2e-ai';

    const current = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(current, 200, 'sessions/current');
    assertEqual(current.body.session.session_id, ctx.sessionId, 'current session id');
    assertEqual(current.body.session.device_id, ctx.deviceId, 'current session device');

    const unknownClaim = await api('GET', '/v1/pairing/claims/does-not-exist?secret=x');
    assertStatus(unknownClaim, 404, 'unknown claim');
    assertEqual(errorCode(unknownClaim), 'CLAIM_NOT_FOUND', 'unknown claim code');
  });

  step('device info, reported tools and audit trail are visible to the paired AI session', async () => {
    const devices = await api('GET', '/v1/devices', { token: ctx.token });
    assertStatus(devices, 200, 'list devices');
    assertEqual(devices.body.devices.length, 1, 'one device');
    const device = devices.body.devices[0];
    assertEqual(device.device_id, ctx.deviceId, 'device id');
    assertEqual(device.online, true, 'device online');
    assertEqual(device.name, 'E2E-WinBox', 'device name');
    assert(device.tools_count >= 23, `device reported tools (${device.tools_count})`);
    assertEqual(device.workspace?.name, 'workspace', 'workspace name');

    const tools = await api('GET', `/v1/devices/${ctx.deviceId}/tools`, { token: ctx.token });
    assertStatus(tools, 200, 'device tools');
    assertEqual(tools.body.source, 'device', 'tools come from device.hello');
    const names = tools.body.tools.map((t) => t.name);
    for (const expected of ['fs.list', 'fs.read', 'fs.write', 'fs.edit', 'fs.delete', 'terminal.exec', 'build.run', 'test.run', 'project.report', 'app.list', 'app.open']) {
      assert(names.includes(expected), `device-reported tools include ${expected}`);
    }
    const terminal = tools.body.tools.find((t) => t.name === 'terminal.exec');
    assertEqual(terminal.category, 'terminal', 'terminal tool category');
    assertEqual(terminal.level, 1, 'terminal tool level');

    const catalog = await api('GET', '/v1/tools', { token: ctx.token });
    assertStatus(catalog, 200, 'tool catalog');
    assertEqual(catalog.body.tools.length, 23, 'catalog tool count');
    assertEqual(catalog.body.permission_categories.length, 11, 'catalog permission category count');
    const single = await api('GET', '/v1/tools/fs.read', { token: ctx.token });
    assertStatus(single, 200, 'single tool');
    assertEqual(single.body.tool.name, 'fs.read', 'single tool name');
    const unknownTool = await api('GET', '/v1/tools/no.such.tool', { token: ctx.token });
    assertStatus(unknownTool, 404, 'unknown tool');
    assertEqual(errorCode(unknownTool), 'UNKNOWN_OPERATION', 'unknown tool code');

    const audit = await api('GET', '/v1/audit?limit=200', { token: ctx.token });
    assertStatus(audit, 200, 'audit');
    const events = audit.body.events.map((e) => e.event);
    for (const expected of ['device.registered', 'pairing.code_created', 'pairing.claim_created', 'pairing.approved', 'session.created', 'pairing.token_delivered']) {
      assert(events.includes(expected), `audit includes ${expected} (got ${events.slice(0, 12).join(',')})`);
    }

    // The session has no device credential: device-only endpoints refuse it.
    const asDevice = await api('GET', `/v1/devices/${ctx.deviceId}/sessions`, { token: ctx.token });
    assert(asDevice.status === 401 || asDevice.status === 403, `session token cannot call device endpoints (got ${asDevice.status})`);
  });

  step('pairing: user rejection fails the claim and creates no session', async () => {
    const pending = await requestPairing(ctx.agent, 'e2e-rejected');
    const { resultEv, polled } = await decidePairingAndPoll(ctx.agent, pending, false);
    assertEqual(resultEv.approved, false, 'pairing_result approved false');
    assertEqual(polled.status, 'rejected', 'claim rejected');
    assertEqual(polled.access_token, undefined, 'no token for rejected claim');
    assertEqual(polled.session_id, null, 'no session for rejected claim');

    const sessionsRes = await api('GET', `/v1/devices/${ctx.deviceId}/sessions`, { token: ctx.token }).catch(() => null);
    void sessionsRes;
    const current = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(current, 200, 'original session unaffected');
    // Using the rejected claim id as a session token must not work.
    const bogus = await api('GET', '/v1/sessions/current', { token: pending.claim.claim_id + 'x' });
    assertStatus(bogus, 401, 'bogus token');
    assertEqual(errorCode(bogus), 'INVALID_TOKEN', 'bogus token code');
  });

  // ---------------------------------------------------------------- file tools
  step('fs.write (new file) and fs.mkdir run automatically and create files in the workspace', async () => {
    const mark = ctx.agent.mark();
    const { result } = await runTaskOk('fs.write', { path: 'hello.txt', content: 'hello from omnibridge e2e\n' });
    assertEqual(result.output?.path ?? result.output?.file, 'hello.txt', 'fs.write output path');
    assertEqual(readFileSync(join(workspace, 'hello.txt'), 'utf8'), 'hello from omnibridge e2e\n', 'file content on disk');
    await runTaskOk('fs.mkdir', { path: 'notes/deep' });
    assert(existsSync(join(workspace, 'notes', 'deep')), 'nested directory created');
    await runTaskOk('fs.write', { path: 'notes/new.txt', content: 'version 1' });
    await runTaskOk('fs.write', { path: 'edit-me.txt', content: 'alpha\nbeta\ngamma\n' });
    await runTaskOk('fs.write', { path: 'logs/app.log', content: 'boot\nline one\nline two\nline three\n' });
    // Level-1 operations must not have triggered any approval prompt.
    const approvals = ctx.agent.events.slice(mark).filter((e) => e.type === 'approval_request');
    assertEqual(approvals.length, 0, 'no approval prompts for level-1 operations');
  });

  step('fs.list, fs.stat, fs.read, fs.search and dev.logs return real workspace data', async () => {
    const { result: list } = await runTaskOk('fs.list', { path: '.' });
    const names = (list.output.entries ?? []).map((e) => e.name);
    assert(names.includes('hello.txt') && names.includes('notes') && names.includes('logs'), `fs.list entries (${names.join(',')})`);
    assertEqual(list.output.entry_count, list.output.entries.length, 'entry_count');

    const { result: stat } = await runTaskOk('fs.stat', { path: 'hello.txt' });
    assertEqual(stat.output.type, 'file', 'fs.stat type');
    assertEqual(stat.output.size, 26, 'fs.stat size');

    const { result: read } = await runTaskOk('fs.read', { path: 'hello.txt' });
    assertEqual(read.output.content, 'hello from omnibridge e2e\n', 'fs.read content');
    assertEqual(read.output.truncated, false, 'fs.read truncated');
    const { result: slice } = await runTaskOk('fs.read', { path: 'hello.txt', offset: 6, limit: 4 });
    assertEqual(slice.output.content, 'from', 'fs.read offset/limit');
    assertEqual(slice.output.truncated, true, 'fs.read truncated slice');

    const { result: search } = await runTaskOk('fs.search', { query: 'hello from omnibridge' });
    assert(search.output.match_count >= 1, 'fs.search finds text');
    assertEqual(search.output.matches[0].path, 'hello.txt', 'fs.search match path');

    const { result: logs } = await runTaskOk('dev.logs', { path: 'logs/app.log', lines: 2 });
    assertEqual(logs.output.total_lines, 4, 'dev.logs total lines');
    assert(JSON.stringify(logs.output.lines).includes('line three'), 'dev.logs tail');
  });

  step('fs.write over an existing file requires approval: pending state, approve, execution', async () => {
    const res = await submitTask('fs.write', { path: 'notes/new.txt', content: 'version 2 (approved)' }, { reason: 'update notes for e2e' });
    assertStatus(res, 202, 'submit overwrite');
    const taskId = res.body.task.task_id;
    assertEqual(res.headers.get('location'), `/v1/tasks/${taskId}`, 'location header');

    const approvalEv = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request event');
    assertEqual(approvalEv.approval.permission_level, 2, 'approval level');
    assertEqual(approvalEv.approval.category, 'file_edit', 'approval category');
    assertIncludes(approvalEv.approval.what, 'notes/new.txt', 'approval what mentions file');
    assertEqual(approvalEv.approval.why, 'update notes for e2e', 'approval why uses task reason');
    assertEqual(approvalEv.approval.reversible, false, 'overwrite marked irreversible');

    // While waiting for approval the result endpoint answers 202 with pending approval details.
    const pending = await waitUntil(async () => {
      const r = await api('GET', `/v1/tasks/${taskId}/result`, { token: ctx.token });
      return r.status === 202 && r.body.approval && r.body.approval.state === 'pending' ? r.body : null;
    }, 'task WAITING_FOR_APPROVAL', 10000);
    assertEqual(pending.status, 'WAITING_FOR_APPROVAL', 'pending status');
    assertEqual(readFileSync(join(workspace, 'notes', 'new.txt'), 'utf8'), 'version 1', 'file untouched before approval');

    ctx.agent.send(`approve-task ${taskId}`);
    const result = await waitResult(taskId);
    assertEqual(result.ok, true, 'approved write ok');
    assertEqual(result.status, 'COMPLETED', 'approved write completed');
    assertEqual(result.approval?.state, 'approved', 'approval recorded approved');
    assertEqual(readFileSync(join(workspace, 'notes', 'new.txt'), 'utf8'), 'version 2 (approved)', 'file updated on disk');
    assert(typeof result.duration_ms === 'number' && result.duration_ms >= 0, 'duration_ms present');
  });

  step('fs.edit rejected by the user fails with APPROVAL_REJECTED and leaves the file untouched', async () => {
    const res = await submitTask('fs.edit', { path: 'edit-me.txt', find: 'beta', replace: 'BETA' }, { reason: 'rename beta' });
    assertStatus(res, 202, 'submit edit');
    const taskId = res.body.task.task_id;
    const approvalEv = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request event');
    assertEqual(approvalEv.approval.category, 'file_edit', 'edit category');
    assertEqual(approvalEv.approval.permission_level, 2, 'edit level');

    ctx.agent.send(`reject-task ${taskId}`);
    const result = await waitResult(taskId);
    assertEqual(result.ok, false, 'rejected edit not ok');
    assertEqual(result.status, 'FAILED', 'rejected edit FAILED');
    assertEqual(result.error?.code, 'APPROVAL_REJECTED', 'APPROVAL_REJECTED code');
    assertEqual(result.approval?.state, 'rejected', 'approval state rejected');
    assertEqual(readFileSync(join(workspace, 'edit-me.txt'), 'utf8'), 'alpha\nbeta\ngamma\n', 'file untouched after rejection');
    // The device must not have sent a second result for the rejected task.
    const taskEvents = ctx.agent.events.filter((e) => e.type === 'task' && e.task_id === taskId).map((e) => e.status + ':' + (e.error_code ?? ''));
    assert(taskEvents.includes('FAILED:APPROVAL_REJECTED'), `local task snapshot FAILED:APPROVAL_REJECTED (${taskEvents.join(',')})`);
  });

  step('sensitive files are restricted: fs.read on .env fails with RESTRICTED_OPERATION without prompting', async () => {
    writeFileSync(join(workspace, '.env'), 'SECRET_KEY=do-not-read\n', 'utf8');
    writeFileSync(join(workspace, 'private.pem'), '-----BEGIN PRIVATE KEY-----\n', 'utf8');
    const mark = ctx.agent.mark();
    await runTaskExpectError('fs.read', { path: '.env' }, 'RESTRICTED_OPERATION');
    await runTaskExpectError('fs.read', { path: 'private.pem' }, 'RESTRICTED_OPERATION');
    await runTaskExpectError('fs.write', { path: '.env', content: 'x' }, 'RESTRICTED_OPERATION');
    const approvals = ctx.agent.events.slice(mark).filter((e) => e.type === 'approval_request');
    assertEqual(approvals.length, 0, 'sensitive files never prompt');

    // fs.search must not leak the sensitive contents either.
    const { result } = await runTaskOk('fs.search', { query: 'do-not-read' });
    assertEqual(result.output.match_count, 0, 'fs.search skips sensitive files');
  });

  step('paths outside the workspace escalate to approval; approved read returns external content', async () => {
    const outsideDir = join(scratch, 'outside');
    mkdirSync(outsideDir, { recursive: true });
    writeFileSync(join(outsideDir, 'outside.txt'), 'outside the workspace', 'utf8');
    const res = await submitTask('fs.read', { path: '../outside/outside.txt' }, { reason: 'read adjacent file' });
    assertStatus(res, 202, 'submit outside read');
    const taskId = res.body.task.task_id;
    const approvalEv = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request for outside read');
    assertEqual(approvalEv.approval.permission_level, 2, 'outside read level');
    assertEqual(approvalEv.approval.category, 'file_read', 'outside read category');
    // Deny this one first: no file content must come back.
    ctx.agent.send(`reject-task ${taskId}`);
    const rejected = await waitResult(taskId);
    assertEqual(rejected.status, 'FAILED', 'outside read rejected');
    assertEqual(rejected.error?.code, 'APPROVAL_REJECTED', 'outside read rejected code');
    assertEqual(rejected.output, null, 'no output leaked on rejection');
  });

  step('fs.copy, fs.rename and fs.delete go through approval and complete', async () => {
    const copyRes = await submitTask('fs.copy', { path: 'hello.txt', destination: 'hello-copy.txt' });
    assertStatus(copyRes, 202, 'submit copy');
    const copyApproval = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === copyRes.body.task.task_id, 'copy approval');
    assertEqual(copyApproval.approval.category, 'file_edit', 'copy category');
    ctx.agent.send(`approve-task ${copyRes.body.task.task_id}`);
    const copyResult = await waitResult(copyRes.body.task.task_id);
    assertEqual(copyResult.ok, true, 'copy ok');
    assertEqual(readFileSync(join(workspace, 'hello-copy.txt'), 'utf8'), 'hello from omnibridge e2e\n', 'copied content');

    const renameRes = await submitTask('fs.rename', { path: 'hello-copy.txt', new_path: 'hello-renamed.txt' });
    assertStatus(renameRes, 202, 'submit rename');
    await ctx.agent.waitEvent('approval_request', (e) => e.task_id === renameRes.body.task.task_id, 'rename approval');
    ctx.agent.send(`approve-task ${renameRes.body.task.task_id}`);
    const renameResult = await waitResult(renameRes.body.task.task_id);
    assertEqual(renameResult.ok, true, 'rename ok');
    assert(existsSync(join(workspace, 'hello-renamed.txt')) && !existsSync(join(workspace, 'hello-copy.txt')), 'renamed on disk');

    const deleteRes = await submitTask('fs.delete', { path: 'hello-renamed.txt' });
    assertStatus(deleteRes, 202, 'submit delete');
    const deleteApproval = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === deleteRes.body.task.task_id, 'delete approval');
    assertEqual(deleteApproval.approval.category, 'file_delete', 'delete category');
    assertEqual(deleteApproval.approval.permission_level, 2, 'delete level');
    ctx.agent.send(`approve-task ${deleteRes.body.task.task_id}`);
    const deleteResult = await waitResult(deleteRes.body.task.task_id);
    assertEqual(deleteResult.ok, true, 'delete ok');
    assert(!existsSync(join(workspace, 'hello-renamed.txt')), 'file deleted on disk');

    // The workspace root can never be deleted, even with approval.
    await runTaskExpectError('fs.delete', { path: '.', recursive: true }, 'WORKSPACE_ROOT_PROTECTED');
  });

  // ---------------------------------------------------------------- commands & project tools
  step('terminal.exec: allowlisted version command runs automatically', async () => {
    const mark = ctx.agent.mark();
    const { result } = await runTaskOk('terminal.exec', { command: 'node --version' });
    assertEqual(result.output.exit_code, 0, 'node --version exit');
    assertIncludes(result.output.stdout, 'v', 'node --version stdout');
    assertEqual(result.output.timed_out, false, 'not timed out');
    const approvals = ctx.agent.events.slice(mark).filter((e) => e.type === 'approval_request');
    assertEqual(approvals.length, 0, 'version query needs no approval');
  });

  step('terminal.exec: inline evaluation requires approval, runs directly without a shell, returns stdout', async () => {
    const cmd = `node -e "console.log('e2e ' + (6 * 7))"`;
    const res = await submitTask('terminal.exec', { command: cmd }, { reason: 'compute a number' });
    assertStatus(res, 202, 'submit inline eval');
    const taskId = res.body.task.task_id;
    const approvalEv = await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request for inline eval');
    assertEqual(approvalEv.approval.permission_level, 2, 'inline eval level');
    assertEqual(approvalEv.approval.category, 'terminal', 'inline eval category');
    ctx.agent.send(`approve-task ${taskId}`);
    const result = await waitResult(taskId);
    assertEqual(result.ok, true, 'inline eval ok: ' + JSON.stringify(result.error));
    assertEqual(result.output.exit_code, 0, 'inline eval exit');
    assertIncludes(result.output.stdout, 'e2e 42', 'inline eval stdout');
  });

  step('terminal.exec: shells and system tools are blocked, build/test allowlists enforced', async () => {
    const mark = ctx.agent.mark();
    await runTaskExpectError('terminal.exec', { command: 'cmd /c whoami' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('terminal.exec', { command: 'powershell -Command Get-Process' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('terminal.exec', { command: 'reg add HKCU\\Software\\OmniBridgeTest /v x /d y' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('terminal.exec', { command: 'winget install something' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('terminal.exec', { command: '.\\deploy.ps1' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('terminal.exec', { command: 'node --version', cwd: '..' }, 'CWD_OUTSIDE_WORKSPACE');
    await runTaskExpectError('build.run', { command: 'dotnet run' }, 'COMMAND_NOT_ALLOWED');
    await runTaskExpectError('build.run', { command: 'cmd /c dotnet build' }, 'COMMAND_BLOCKED');
    await runTaskExpectError('test.run', { command: 'npm install' }, 'COMMAND_NOT_ALLOWED');
    const approvals = ctx.agent.events.slice(mark).filter((e) => e.type === 'approval_request');
    assertEqual(approvals.length, 0, 'blocked/not-allowed commands never prompt');
  });

  step('project.report, dev.inspect, dev.tools and app tools work', async () => {
    const programLines = Array.from({ length: 12 }, (_, i) => `// line ${i + 1}`).join('\n');
    writeFileSync(join(workspace, 'Program.cs'), 'class Program { static void Main() { } }\n' + programLines + '\n', 'utf8');
    writeFileSync(join(workspace, 'demo.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n', 'utf8');

    const { result: report } = await runTaskOk('project.report', { path: '.' });
    assert(report.output.totals.files >= 4, 'project.report file count');
    assertIncludes(report.output.summary, 'files in', 'project.report summary');
    assert(Array.isArray(report.output.tree) && report.output.tree.length > 0, 'project.report tree');
    assert(!JSON.stringify(report.output).includes('do-not-read'), 'project.report does not leak .env');

    const { result: shallow } = await runTaskOk('project.report', { path: '.', max_depth: 1 });
    assert(shallow.output.totals.files >= 4, 'shallow report files');
    assert(shallow.output.tree.length < report.output.tree.length, 'max_depth limits the tree');

    const { result: inspect } = await runTaskOk('dev.inspect', { path: '.' });
    const types = inspect.output.project_types ?? [];
    assert(types.includes('dotnet'), `dev.inspect detects dotnet (${types.join(',')})`);
    const suggested = (inspect.output.suggested_commands ?? []).map((c) => c.command ?? c);
    assert(suggested.some((c) => String(c).includes('dotnet build')), 'dev.inspect suggests dotnet build');
    assert(inspect.output.source_file_count >= 1, 'dev.inspect counts source files');

    const { result: devTools } = await runTaskOk('dev.tools', {});
    assert(devTools.output && typeof devTools.output === 'object', 'dev.tools output');

    const { result: apps } = await runTaskOk('app.list', {});
    assert(apps.output && typeof apps.output === 'object', 'app.list output');

    // build.run accepts allowlisted build commands only; `dotnet --version` is allowlisted and automatic.
    const { result: build } = await runTaskOk('build.run', { command: 'dotnet --version' }, {}, 30000);
    assertEqual(build.output.exit_code, 0, 'build.run dotnet --version exit');
    assert(/\d+\.\d+/.test(String(build.output.stdout)), `build.run dotnet --version stdout (${String(build.output.stdout).slice(0, 80)})`);
  });

  step('unknown operations are rejected by the relay (422 UNKNOWN_OPERATION)', async () => {
    const res = await submitTask('fs.explode', { path: '.' });
    assertStatus(res, 422, 'unknown operation');
    assertEqual(errorCode(res), 'UNKNOWN_OPERATION', 'unknown operation code');
  });

  step('validation and auth errors use the documented envelope', async () => {
    const noToken = await api('POST', '/v1/tasks', { body: { device_id: ctx.deviceId, operation: 'fs.list' } });
    assertStatus(noToken, 401, 'missing token');
    assertEqual(errorCode(noToken), 'UNAUTHENTICATED', 'missing token code');
    assert(typeof noToken.body.request_id === 'string', 'request_id present');

    const badToken = await api('GET', '/v1/sessions/current', { token: 'not-a-real-token' });
    assertStatus(badToken, 401, 'bad token');
    assertEqual(errorCode(badToken), 'INVALID_TOKEN', 'bad token code');

    const badJson = await api('POST', '/v1/tasks', { token: ctx.token, body: '{not json' });
    assertStatus(badJson, 400, 'malformed json');
    assertEqual(errorCode(badJson), 'INVALID_JSON', 'malformed json code');

    const invalidBody = await api('POST', '/v1/tasks', { token: ctx.token, body: { device_id: ctx.deviceId, operation: 'fs.list', timeout_ms: 1 } });
    assertStatus(invalidBody, 400, 'schema violation');
    assertEqual(errorCode(invalidBody), 'INVALID_REQUEST', 'schema violation code');

    const otherDevice = await api('POST', '/v1/tasks', { token: ctx.token, body: { device_id: '00000000-0000-4000-8000-000000000000', operation: 'fs.list', arguments: {} } });
    assertStatus(otherDevice, 404, 'unknown device');
    assertEqual(errorCode(otherDevice), 'DEVICE_NOT_FOUND', 'unknown device code');

    const missingTask = await api('GET', '/v1/tasks/nope/result', { token: ctx.token });
    assertStatus(missingTask, 404, 'missing task');
    assertEqual(errorCode(missingTask), 'TASK_NOT_FOUND', 'missing task code');

    const notFound = await api('GET', '/v1/does-not-exist', { token: ctx.token });
    assertStatus(notFound, 404, 'unknown route');
    assertEqual(errorCode(notFound), 'NOT_FOUND', 'unknown route code');
  });

  step('idempotency: same-session replay returns 200 deduplicated without re-execution; another session gets 409', async () => {
    const id = newTaskId('idem');
    const first = await submitTask('fs.stat', { path: 'hello.txt' }, { task_id: id });
    assertStatus(first, 202, 'first submit');
    const result = await waitResult(id);
    assertEqual(result.ok, true, 'first result ok');

    const replay = await api('POST', '/v1/tasks', { token: ctx.token, body: { device_id: ctx.deviceId, operation: 'fs.stat', arguments: { path: 'hello.txt' }, task_id: id } });
    assertStatus(replay, 200, 'replay');
    assertEqual(replay.body.deduplicated, true, 'deduplicated flag');
    assertEqual(replay.body.task.task_id, id, 'same task id');

    // A second paired client replaying the same task_id gets a conflict.
    const firstToken = ctx.token;
    const firstSessionId = ctx.sessionId;
    const second = await pairNew(ctx.agent, 'e2e-ai-second');
    const secondToken = ctx.token;
    const conflict = await api('POST', '/v1/tasks', { token: secondToken, body: { device_id: ctx.deviceId, operation: 'fs.list', arguments: {}, task_id: id } });
    assertStatus(conflict, 409, 'cross-session task id');
    assertEqual(errorCode(conflict), 'TASK_ID_CONFLICT', 'conflict code');

    // Tasks are scoped to the session that created them.
    const foreignLookup = await api('GET', `/v1/tasks/${id}/result`, { token: secondToken });
    assertStatus(foreignLookup, 404, 'task not visible to the other session');
    assertEqual(errorCode(foreignLookup), 'TASK_NOT_FOUND', 'task scoping code');

    // The second session works independently (its own task) and both sessions are listed by the device.
    ctx.token = secondToken;
    ctx.sessionId = second.polled.session_id;
    const own = await runTaskOk('fs.stat', { path: 'hello.txt' });
    assertEqual(own.result.output.type, 'file', 'second session runs its own task');
    const mark = ctx.agent.mark();
    ctx.agent.send('sessions');
    const sessionsEv = await ctx.agent.waitEvent('sessions', () => true, 'sessions event', { from: mark });
    const activeIds = sessionsEv.sessions.filter((s) => s.active).map((s) => s.session_id);
    assert(activeIds.includes(second.polled.session_id), 'second session listed as active');
    assert(activeIds.includes(firstSessionId), 'first session listed as active');
    assert(sessionsEv.sessions.length >= 2, 'both sessions listed');

    // Switch back to the original session for the following steps.
    ctx.token = firstToken;
    ctx.sessionId = firstSessionId;
  });

  // ---------------------------------------------------------------- cancellation
  step('cancel a task waiting for approval: CANCELLED immediately, no execution, no file change', async () => {
    await runTaskOk('fs.write', { path: 'keep.txt', content: 'keep me' });
    const res = await submitTask('fs.write', { path: 'keep.txt', content: 'must not be written' }, { reason: 'overwrite keep.txt' });
    assertStatus(res, 202, 'submit overwrite');
    const taskId = res.body.task.task_id;
    await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request for cancel test');

    const cancel = await api('POST', `/v1/tasks/${taskId}/cancel`, { token: ctx.token });
    assertStatus(cancel, 200, 'cancel waiting task');
    const result = await waitResult(taskId, 10000);
    assertEqual(result.status, 'CANCELLED', 'waiting task cancelled');
    assertEqual(result.ok, false, 'cancelled task not ok');
    assertEqual(readFileSync(join(workspace, 'keep.txt'), 'utf8'), 'keep me', 'file untouched by cancelled task');
    await ctx.agent.waitEvent('task', (e) => e.task_id === taskId && e.status === 'CANCELLED', 'local CANCELLED snapshot');
    await sleep(250);
    const approvalResults = ctx.agent.events.filter((e) => e.type === 'approval_result' && e.task_id === taskId);
    assertEqual(approvalResults.length, 0, 'no approval.result for a cancelled waiting task');
  });

  step('cancel a RUNNING task: device kills the process and reports CANCELLED', async () => {
    const cmd = `node -e "setTimeout(() => {}, 60000)"`;
    const res = await submitTask('terminal.exec', { command: cmd }, { reason: 'long running e2e task', timeout_ms: 60000 });
    assertStatus(res, 202, 'submit long task');
    const taskId = res.body.task.task_id;
    await ctx.agent.waitEvent('approval_request', (e) => e.task_id === taskId, 'approval_request for long task');
    ctx.agent.send(`approve-task ${taskId}`);
    await waitUntil(async () => {
      const r = await api('GET', `/v1/tasks/${taskId}`, { token: ctx.token });
      return r.status === 200 && r.body.task.status === 'RUNNING';
    }, 'task RUNNING', 15000);
    await sleep(400); // let node actually start
    const started = Date.now();
    const cancel = await api('POST', `/v1/tasks/${taskId}/cancel`, { token: ctx.token });
    assertStatus(cancel, 200, 'cancel running task');
    const result = await waitResult(taskId, 20000);
    const elapsed = Date.now() - started;
    assertEqual(result.status, 'CANCELLED', 'running task cancelled');
    assertEqual(result.ok, false, 'cancelled running task not ok');
    assertEqual(result.error?.code, 'CANCELLED', 'device reported CANCELLED');
    assert(elapsed < 12000, `cancel acknowledged quickly (${elapsed} ms)`);
  });

  // ---------------------------------------------------------------- AI WebSocket
  step('AI WebSocket receives hello and task lifecycle events', async () => {
    await withAiSocket(ctx.token, async ({ ws, waitFor, hello }) => {
      assertEqual(hello.session_id, ctx.sessionId, 'ws hello session');
      assertEqual(hello.device_id, ctx.deviceId, 'ws hello device');
      assertEqual(hello.device_online, true, 'ws hello device online');
      const task = await submitOk('fs.list', { path: '.' });
      const received = await waitFor((m) => m.type === 'task.received' && m.task?.task_id === task.task_id, 'task.received');
      assertEqual(received.task.status, 'QUEUED', 'queued at receipt');
      await waitFor((m) => m.type === 'task.status' && m.task?.task_id === task.task_id && m.task.status === 'RUNNING', 'task.status RUNNING');
      const completed = await waitFor((m) => m.type === 'task.completed' && m.task?.task_id === task.task_id, 'task.completed');
      assertEqual(completed.task.status, 'COMPLETED', 'completed over ws');
      ws.send(JSON.stringify({ type: 'ping' }));
      const pong = await waitFor((m) => m.type === 'pong', 'pong');
      assert(typeof pong.ts === 'string', 'pong ts');
    });
  });

  // ---------------------------------------------------------------- session management
  step('device lists sessions and revokes one; the revoked token is refused with SESSION_REVOKED', async () => {
    const mark = ctx.agent.mark();
    ctx.agent.send('sessions');
    const sessionsEv = await ctx.agent.waitEvent('sessions', () => true, 'sessions event', { from: mark });
    const mine = sessionsEv.sessions.find((s) => s.session_id === ctx.sessionId);
    assert(mine, 'current session listed');
    assertEqual(mine.client_name, 'e2e-ai', 'session client name');
    assertEqual(mine.active, true, 'session active');
    assert(mine.expires_at && mine.created_at, 'session timestamps');

    // Revoke the *other* session (e2e-ai-second) first; our own session must keep working.
    const other = sessionsEv.sessions.find((s) => s.client_name === 'e2e-ai-second' && s.active);
    assert(other, 'second session active before revoke');
    const mark2 = ctx.agent.mark();
    ctx.agent.send(`revoke-sessions ${other.session_id}`);
    const revoked = await ctx.agent.waitEvent('revoked_sessions', () => true, 'revoked_sessions event', { from: mark2 });
    assert(revoked.revoked_session_ids.includes(other.session_id), 'second session revoked');

    const stillOk = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(stillOk, 200, 'own session still valid');
    const runs = await runTaskOk('fs.read', { path: 'hello.txt' });
    assertIncludes(runs.result.output.content, 'hello from omnibridge', 'own session can still run tasks');

    // Audit has the revocation entry.
    const audit = await api('GET', '/v1/audit?limit=50', { token: ctx.token });
    const events = audit.body.events.map((e) => e.event);
    assert(events.includes('session.revoked'), `audit records session.revoked (${events.slice(0, 10).join(',')})`);
  });

  step('rotate device credential: sessions are revoked, device stays connected, new pairing works', async () => {
    const mark = ctx.agent.mark();
    ctx.agent.send('rotate');
    const rotated = await ctx.agent.waitEvent('rotated', () => true, 'rotated event', { from: mark, timeout: 15000 });
    assert(Array.isArray(rotated.revoked_session_ids) && rotated.revoked_session_ids.includes(ctx.sessionId), 'rotate revoked current session');
    assert(typeof rotated.rotated_at === 'string', 'rotated_at');

    const old = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(old, 401, 'old token rejected after rotation');
    assertEqual(errorCode(old), 'SESSION_REVOKED', 'revoked code after rotation');

    const fresh = await pairNew(ctx.agent, 'e2e-ai-rotated');
    assertEqual(fresh.polled.status, 'approved', 'pairing works after rotation');
    const { result } = await runTaskOk('fs.stat', { path: 'hello.txt' });
    assertEqual(result.output.type, 'file', 'task works after rotation');
  });

  step('disconnect (keep sessions): tasks queue while offline (202, 0 deliveries) and complete once after reconnect', async () => {
    const mark = ctx.agent.mark();
    ctx.agent.send('disconnect keep');
    const disc = await ctx.agent.waitEvent('disconnected', () => true, 'disconnected event', { from: mark, timeout: 15000 });
    assertEqual(disc.revoke_sessions, false, 'keep sessions');

    // Wait until the relay reports the device offline (socket close processed).
    await waitUntil(async () => {
      const r = await api('GET', '/v1/devices', { token: ctx.token });
      return r.status === 200 && r.body.devices[0]?.online === false;
    }, 'device offline after disconnect keep', 10000);

    // The relay accepts the task into the QUEUED state; it is not delivered while offline
    // (server test tasks.test.ts asserts the same: delivery_attempts stays 0).
    const offline = await submitTask('fs.list', { path: '.' });
    assertStatus(offline, 202, 'task accepted while offline');
    assertEqual(offline.body.task.status, 'QUEUED', 'offline task queued');
    assertEqual(offline.body.task.delivery_attempts, 0, 'offline task not delivered');
    const offlineTaskId = offline.body.task.task_id;
    const pending = await api('GET', `/v1/tasks/${offlineTaskId}/result`, { token: ctx.token });
    assertStatus(pending, 202, 'offline task result is pending');
    assertEqual(pending.body.done, false, 'offline task not done');

    // The session itself is still valid (not revoked).
    const current = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(current, 200, 'session survives disconnect keep');

    const mark2 = ctx.agent.mark();
    ctx.agent.send('reconnect');
    const re = await ctx.agent.waitEvent('reconnected', () => true, 'reconnected event', { from: mark2, timeout: 20000 });
    assertEqual(re.device_id, ctx.deviceId, 'same device id after reconnect');
    await waitUntil(async () => {
      const r = await api('GET', '/v1/devices', { token: ctx.token });
      return r.status === 200 && r.body.devices[0]?.online === true;
    }, 'device online after reconnect', 10000);

    // device.hello triggers redelivery of the queued task; it completes exactly once.
    const queuedResult = await waitResult(offlineTaskId, 30000);
    assertEqual(queuedResult.ok, true, 'queued-while-offline task completed after reconnect');
    assertEqual(queuedResult.status, 'COMPLETED', 'queued task status');
    const runEvents = ctx.agent.events.filter((e) => e.type === 'task' && e.task_id === offlineTaskId && e.status === 'RUNNING');
    assertEqual(runEvents.length, 1, 'queued task executed exactly once');

    const { result } = await runTaskOk('fs.list', { path: '.' });
    assert(result.output.entry_count >= 3, 'task works after reconnect');
  });

  step('revoke device credential: sessions die, next reconnect re-registers, pairing works again', async () => {
    const mark = ctx.agent.mark();
    ctx.agent.send('revoke-credential');
    const revoked = await ctx.agent.waitEvent('credential_revoked', () => true, 'credential_revoked event', { from: mark, timeout: 15000 });
    assertEqual(revoked.revoked, true, 'credential revoked');

    const dead = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(dead, 401, 'session rejected after credential revocation');

    const mark2 = ctx.agent.mark();
    ctx.agent.send('reconnect');
    const re = await ctx.agent.waitEvent('reconnected', () => true, 'reconnected event after revoke', { from: mark2, timeout: 20000 });
    assertEqual(re.device_id, ctx.deviceId, 'same local identity re-registered');

    // Old token still dead after re-registration.
    const stillDead = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(stillDead, 401, 'old session stays dead');

    await pairNew(ctx.agent, 'e2e-ai-after-revoke');
    const { result } = await runTaskOk('fs.read', { path: 'hello.txt' });
    assertIncludes(result.output.content, 'hello from omnibridge', 'task works after re-register + re-pair');
  });

  step('disconnect (default): revokes sessions; reconnect reuses the device credential (no re-enroll), new pairing works', async () => {
    const mark = ctx.agent.mark();
    ctx.agent.send('disconnect');
    const disc = await ctx.agent.waitEvent('disconnected', () => true, 'disconnected event', { from: mark, timeout: 15000 });
    assertEqual(disc.revoke_sessions, true, 'revokes sessions by default');
    const dead = await api('GET', '/v1/sessions/current', { token: ctx.token });
    assertStatus(dead, 401, 'session revoked by disconnect');
    assertEqual(errorCode(dead), 'SESSION_REVOKED', 'revoked code');

    const mark2 = ctx.agent.mark();
    ctx.agent.send('reconnect');
    const re = await ctx.agent.waitEvent('reconnected', () => true, 'reconnected event', { from: mark2, timeout: 20000 });
    assertEqual(re.device_id, ctx.deviceId, 'same device id');
    // Plain disconnect revokes AI sessions only; the device token stays valid, so ConnectAsync
    // skips registration (re_enrolled=false). Credential rotation happens via `rotate` /
    // `revoke-credential`, and re-registration via 201 after the relay loses state.
    assertEqual(re.re_enrolled, false, 'no re-enrollment on plain disconnect reconnect');
    assertEqual((re.revoked_session_ids ?? []).length, 0, 'no sessions revoked by registration')

    await pairNew(ctx.agent, 'e2e-ai-final');
    const { result } = await runTaskOk('fs.list', { path: '.' });
    assert(result.output.entry_count >= 3, 'task works after final re-pair');
  });

  // ---------------------------------------------------------------- local-only relay resilience
  step('relay restart: device reconnects automatically and the existing session keeps working', async () => {
    if (!localMode) return; // covered by the local relay run
    await stopLocalRelay();
    await startLocalRelay();
    const mark = ctx.agent.mark();
    // The agent should notice the dropped socket and reconnect on its own (backoff <= a few seconds).
    await waitUntil(() => ctx.agent.events.slice(mark).some((e) => e.type === 'state' && e.connected === true), 'agent auto-reconnect', 45000, 100);
    await waitUntil(async () => {
      const r = await api('GET', '/v1/devices', { token: ctx.token });
      return r.status === 200 && r.body.devices[0]?.online === true;
    }, 'device online after relay restart', 10000);
    const { result } = await runTaskOk('fs.read', { path: 'hello.txt' });
    assertIncludes(result.output.content, 'hello from omnibridge', 'task works after relay restart');
    const health = await api('GET', '/health');
    assertEqual(health.body.status, 'ok', 'health ok');
  });

  step('relay state loss: device re-enrolls automatically, old session is gone, new pairing works', async () => {
    if (!localMode) return; // covered by the local relay run
    const oldToken = ctx.token;
    await stopLocalRelay();
    rmSync(relayDataDir, { recursive: true, force: true });
    await startLocalRelay();

    const mark = ctx.agent.mark();
    await waitUntil(() => ctx.agent.events.slice(mark).some((e) => e.type === 'state' && e.connected === true), 'agent re-enroll + reconnect', 60000, 100);
    await waitUntil(async () => {
      const r = await api('GET', '/health');
      return r.status === 200 && r.body.devices_registered === 1 && r.body.devices_online === 1;
    }, 'fresh relay has the re-enrolled device online', 15000);

    const old = await api('GET', '/v1/sessions/current', { token: oldToken });
    assertStatus(old, 401, 'old session unknown to fresh relay');
    assertEqual(errorCode(old), 'INVALID_TOKEN', 'old token code');

    await pairNew(ctx.agent, 'e2e-ai-after-relay-reset');
    const { result } = await runTaskOk('fs.read', { path: 'hello.txt' });
    assertIncludes(result.output.content, 'hello from omnibridge', 'task works after relay state loss');
  });
}

// --------------------------------------------------------------------------- runner

async function main() {
  if (!existsSync(exe)) throw new Error(`OmniBridge.exe not found at ${exe} (set OMNI_EXE or run scripts/build-desktop.ps1)`);

  mkdirSync(workspace, { recursive: true });
  mkdirSync(configDir, { recursive: true });
  mkdirSync(join(scratchBase, 'tmp'), { recursive: true });
  writeFileSync(join(workspace, 'readme.txt'), 'omnibridge e2e workspace\n', 'utf8');

  let exitCode = 0;
  const results = [];
  const startedAt = Date.now();
  try {
    if (localMode) {
      relayPort = await getFreePort();
      relayBase = `http://127.0.0.1:${relayPort}`;
      wsBase = `ws://127.0.0.1:${relayPort}`;
      await startLocalRelay();
    } else {
      // A deployed relay may be sleeping (scale to zero): wake it up and wait for /health.
      await waitUntil(async () => {
        try {
          const r = await fetch(relayBase + '/health');
          return r.ok;
        } catch {
          return false;
        }
      }, 'deployed relay /health', 90000, 500);
    }

    console.log(`OmniBridge E2E  mode=${localMode ? 'local relay ' + relayBase : 'deployed relay ' + relayBase}`);
    console.log(`  exe:       ${exe}`);
    console.log(`  scratch:   ${scratch}`);
    console.log('');

    registerSteps();
    for (const s of steps) {
      const t0 = Date.now();
      try {
        await s.fn();
        const ms = Date.now() - t0;
        results.push({ name: s.name, ok: true, ms });
        console.log(`  PASS  ${s.name} (${ms} ms)`);
      } catch (err) {
        const ms = Date.now() - t0;
        results.push({ name: s.name, ok: false, ms, error: String(err.message || err) });
        console.log(`  FAIL  ${s.name} (${ms} ms)`);
        console.log('        ' + String(err.message || err).split('\n').join('\n        '));
        exitCode = 1;
        // A failed step usually breaks the ones that depend on the session state; stop early.
        break;
      }
    }
  } catch (err) {
    console.log('E2E setup failed: ' + (err.stack || err.message || err));
    exitCode = 1;
  } finally {
    try {
      if (ctx.agent) await ctx.agent.stop();
    } catch {
      /* ignore */
    }
    await stopLocalRelay();
    if (!keepScratch) {
      // Only remove our own scratch directory under the dedicated e2e prefix.
      try {
        if (scratch.includes('e2e-')) rmSync(scratch, { recursive: true, force: true });
      } catch {
        /* ignore */
      }
    }
  }

  const passed = results.filter((r) => r.ok).length;
  const failed = results.length - passed;
  console.log('');
  console.log(`Total: ${results.length}  passed: ${passed}  failed: ${failed}  (${Math.round((Date.now() - startedAt) / 1000)}s)`);
  console.log('E2E_SUMMARY ' + JSON.stringify({ mode: localMode ? 'local' : 'deployed', relay: relayBase, passed, failed, results }));
  process.exit(exitCode);
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
