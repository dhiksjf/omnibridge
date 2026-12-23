import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { api, setupPaired, waitUntil } from './helpers.js';

const NativeWebSocket = globalThis.WebSocket;

/** Small AI WebSocket client collecting every event for assertions. */
class AiSocket {
  ws: any;
  events: any[] = [];
  waiters: Array<{ pred: (m: any) => boolean; resolve: (m: any) => void; timer: NodeJS.Timeout }> = [];
  closedInfo: { code: number; reason: string } | null = null;

  constructor(url: string) {
    this.ws = new NativeWebSocket(url);
  }

  async connect(token?: string): Promise<void> {
    await new Promise<void>((resolve, reject) => {
      this.ws.addEventListener('open', () => resolve(), { once: true });
      this.ws.addEventListener('error', () => reject(new Error('ws error')), { once: true });
    });
    this.ws.addEventListener('message', (ev: any) => {
      let msg: any;
      try {
        msg = JSON.parse(typeof ev.data === 'string' ? ev.data : Buffer.from(ev.data).toString('utf8'));
      } catch {
        return;
      }
      const idx = this.waiters.findIndex((w) => w.pred(msg));
      if (idx >= 0) {
        const [w] = this.waiters.splice(idx, 1);
        clearTimeout(w!.timer);
        w!.resolve(msg);
        return;
      }
      this.events.push(msg);
    });
    this.ws.addEventListener('close', (ev: any) => {
      this.closedInfo = { code: ev.code, reason: String(ev.reason ?? '') };
    });
    if (token) this.send({ type: 'auth', token });
  }

  send(msg: Record<string, unknown>): void {
    this.ws.send(JSON.stringify(msg));
  }

  waitFor(pred: (m: any) => boolean, timeoutMs = 4000): Promise<any> {
    const idx = this.events.findIndex(pred);
    if (idx >= 0) {
      const [msg] = this.events.splice(idx, 1);
      return Promise.resolve(msg);
    }
    return new Promise((resolve, reject) => {
      const waiter = {
        pred,
        resolve,
        timer: setTimeout(() => {
          const i = this.waiters.indexOf(waiter);
          if (i >= 0) this.waiters.splice(i, 1);
          reject(new Error(`AiSocket.waitFor timeout; events=${JSON.stringify(this.events.map((e) => e.type))}`));
        }, timeoutMs),
      };
      this.waiters.push(waiter);
    });
  }

  async close(): Promise<void> {
    try {
      this.ws.close();
    } catch {
      // ignore
    }
  }
}

test('task submission validates operation, device ownership and payload', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const unknown = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.nuke', arguments: {} },
    });
    assert.equal(unknown.status, 422);
    assert.equal(unknown.body.error.code, 'UNKNOWN_OPERATION');

    const wrongDevice = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: randomUUID(), operation: 'fs.list', arguments: {} },
    });
    assert.ok([403, 404].includes(wrongDevice.status));

    const badTaskId = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', task_id: 'bad id with spaces' },
    });
    assert.equal(badTaskId.status, 400);
    assert.equal(badTaskId.body.error.code, 'INVALID_REQUEST');

    const badTtl = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', ttl_ms: 10 },
    });
    assert.equal(badTtl.status, 400);

    const badTimeout = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', timeout_ms: 9_999_999 },
    });
    assert.equal(badTimeout.status, 400);

    const noAuth = await api(server.base, 'POST', '/v1/tasks', {
      body: { device_id: device.deviceId, operation: 'fs.list' },
    });
    assert.equal(noAuth.status, 401);
  } finally {
    await closeAll();
  }
});

test('task lifecycle over REST: queued -> running -> progress -> completed', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const submit = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: {
        device_id: device.deviceId,
        operation: 'fs.list',
        arguments: { path: '.' },
        reason: 'List workspace files',
        expected_output: 'JSON list',
      },
    });
    assert.equal(submit.status, 202);
    assert.equal(submit.body.deduplicated, false);
    const task = submit.body.task;
    assert.equal(task.status, 'QUEUED');
    assert.equal(task.operation, 'fs.list');
    assert.equal(task.reason, 'List workspace files');
    assert.equal(task.expected_output, 'JSON list');
    assert.equal(task.timeout_ms, 120000);
    assert.equal(task.ttl_ms, 600000);
    assert.equal(submit.headers.get('location'), `/v1/tasks/${task.task_id}`);

    const delivered = await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === task.task_id);
    assert.equal(delivered.task.operation, 'fs.list');
    assert.deepEqual(delivered.task.arguments, { path: '.' });
    assert.equal(delivered.task.device_id, device.deviceId);
    assert.equal(delivered.task.client_name, 'test-ai');

    // Still queued: result endpoint answers 202.
    const pendingResult = await api(server.base, 'GET', `/v1/tasks/${task.task_id}/result`, { token: session.accessToken });
    assert.equal(pendingResult.status, 202);
    assert.equal(pendingResult.body.done, false);
    assert.equal(pendingResult.body.status, 'QUEUED');

    device.send({ type: 'task.status', task_id: task.task_id, status: 'RUNNING' });
    await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${task.task_id}`, { token: session.accessToken });
      return r.body.task.status === 'RUNNING';
    });

    device.send({ type: 'task.progress', task_id: task.task_id, progress: 42, message: 'reading directory', stage: 'scan' });
    await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${task.task_id}`, { token: session.accessToken });
      return r.body.task.progress === 42;
    });

    device.send({
      type: 'task.result',
      task_id: task.task_id,
      ok: true,
      output: { entries: ['a.txt', 'b.txt'] },
      duration_ms: 12,
    });
    const ack = await device.waitFor((m) => m.type === 'task.result.ack');
    assert.equal(ack.accepted, true);
    assert.equal(ack.task_id, task.task_id);

    const final = await api(server.base, 'GET', `/v1/tasks/${task.task_id}/result`, { token: session.accessToken });
    assert.equal(final.status, 200);
    assert.equal(final.body.done, true);
    assert.equal(final.body.status, 'COMPLETED');
    assert.equal(final.body.ok, true);
    assert.deepEqual(final.body.output, { entries: ['a.txt', 'b.txt'] });
    assert.equal(final.body.error, null);
    assert.equal(final.body.duration_ms, 12);

    // Duplicate result from the device is rejected without changing state.
    device.send({ type: 'task.result', task_id: task.task_id, ok: false, error: { code: 'X', message: 'late duplicate' } });
    const ack2 = await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === task.task_id);
    assert.equal(ack2.accepted, false);
    assert.equal(ack2.reason, 'TASK_ALREADY_TERMINAL');

    const still = await api(server.base, 'GET', `/v1/tasks/${task.task_id}`, { token: session.accessToken });
    assert.equal(still.body.task.status, 'COMPLETED');

    const list = await api(server.base, 'GET', '/v1/tasks?status=COMPLETED', { token: session.accessToken });
    assert.equal(list.status, 200);
    assert.equal(list.body.total, 1);
    assert.equal(list.body.tasks[0].task_id, task.task_id);
  } finally {
    await closeAll();
  }
});

test('idempotency: same session replay returns the existing task, another session conflicts', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const taskId = 'fixed-task-id-001';
    const body = { task_id: taskId, device_id: device.deviceId, operation: 'fs.stat', arguments: { path: 'README.md' } };
    const first = await api(server.base, 'POST', '/v1/tasks', { token: session.accessToken, body });
    assert.equal(first.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);

    // Replay is accepted (200, deduplicated) and does not re-deliver.
    const replay = await api(server.base, 'POST', '/v1/tasks', { token: session.accessToken, body });
    assert.equal(replay.status, 200);
    assert.equal(replay.body.deduplicated, true);
    assert.equal(replay.body.task.task_id, taskId);
    assert.equal(replay.body.task.created_at, first.body.task.created_at);

    device.send({ type: 'task.status', task_id: taskId, status: 'RUNNING' });
    device.send({ type: 'task.result', task_id: taskId, ok: true, output: { size: 10 }, duration_ms: 1 });
    await device.waitFor((m) => m.type === 'task.result.ack');

    const replayAfterDone = await api(server.base, 'POST', '/v1/tasks', { token: session.accessToken, body });
    assert.equal(replayAfterDone.status, 200);
    assert.equal(replayAfterDone.body.task.status, 'COMPLETED');
    assert.equal(replayAfterDone.body.task.result.output.size, 10);

    // Wait briefly and confirm the device never got a second copy of the task.
    await new Promise((r) => setTimeout(r, 150));
    const dup = device.tryNext((m) => m.type === 'task.request' && m.task.task_id === taskId);
    assert.equal(dup, null);

    // Same task_id from a different session => 409
    const { accessToken: otherToken } = await (async () => {
      const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
      const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'other-ai' } });
      const req = await device.waitFor((m) => m.type === 'pairing.request');
      device.send({ type: 'pairing.decision', claim_id: req.claim_id, approved: true });
      await device.waitFor((m) => m.type === 'session.created');
      const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
      return { accessToken: poll.body.access_token as string };
    })();
    const conflict = await api(server.base, 'POST', '/v1/tasks', { token: otherToken, body });
    assert.equal(conflict.status, 409);
    assert.equal(conflict.body.error.code, 'TASK_ID_CONFLICT');

    // Tasks are hidden from other sessions.
    const hidden = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: otherToken });
    assert.equal(hidden.status, 404);
    assert.equal(hidden.body.error.code, 'TASK_NOT_FOUND');
    const hiddenResult = await api(server.base, 'GET', `/v1/tasks/${taskId}/result`, { token: otherToken });
    assert.equal(hiddenResult.status, 404);
    const hiddenCancel = await api(server.base, 'POST', `/v1/tasks/${taskId}/cancel`, { token: otherToken });
    assert.equal(hiddenCancel.status, 404);
  } finally {
    await closeAll();
  }
});

test('approval flow: pending approval -> approved -> completed', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const submit = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.write', arguments: { path: 'notes.txt', content: 'hello' }, reason: 'save notes' },
    });
    const taskId = submit.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);

    device.send({ type: 'task.progress', task_id: taskId, progress: 10, message: 'evaluating policy' });
    device.send({
      type: 'approval.request',
      task_id: taskId,
      approval: {
        permission_level: 2,
        category: 'file_edit',
        what: 'Write 5 bytes to notes.txt',
        why: 'save notes',
        affected: ['notes.txt'],
        consequences: 'Overwrites existing content',
        reversible: true,
      },
    });

    const waiting = await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: session.accessToken });
      return r.body.task.status === 'WAITING_FOR_APPROVAL' ? r.body.task : null;
    });
    assert.equal(waiting.approval.state, 'pending');
    assert.equal(waiting.approval.permission_level, 2);
    assert.equal(waiting.approval.category, 'file_edit');
    assert.equal(waiting.approval.what, 'Write 5 bytes to notes.txt');
    assert.ok(waiting.approval.requested_at);

    // Re-delivered pending tasks surface as WAITING_FOR_APPROVAL with approval info on the result endpoint.
    const res = await api(server.base, 'GET', `/v1/tasks/${taskId}/result`, { token: session.accessToken });
    assert.equal(res.status, 202);
    assert.equal(res.body.approval.state, 'pending');

    device.send({ type: 'approval.result', task_id: taskId, approved: true });
    await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: session.accessToken });
      return r.body.task.approval?.state === 'approved';
    });
    const afterApproval = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: session.accessToken });
    assert.equal(afterApproval.body.task.status, 'WAITING_FOR_APPROVAL');
    assert.ok(afterApproval.body.task.approval.decided_at);

    device.send({ type: 'task.status', task_id: taskId, status: 'RUNNING' });
    device.send({ type: 'task.result', task_id: taskId, ok: true, output: { written: 5 }, duration_ms: 3 });
    await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === taskId);

    const done = await api(server.base, 'GET', `/v1/tasks/${taskId}/result`, { token: session.accessToken });
    assert.equal(done.status, 200);
    assert.equal(done.body.status, 'COMPLETED');
    assert.equal(done.body.approval.state, 'approved');
    assert.deepEqual(done.body.output, { written: 5 });
  } finally {
    await closeAll();
  }
});

test('approval rejection fails the task with APPROVAL_REJECTED', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const submit = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.delete', arguments: { path: 'important.txt' } },
    });
    const taskId = submit.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);
    device.send({
      type: 'approval.request',
      task_id: taskId,
      approval: { permission_level: 2, category: 'file_delete', what: 'Delete important.txt', reversible: false },
    });
    await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: session.accessToken });
      return r.body.task.status === 'WAITING_FOR_APPROVAL';
    });
    device.send({ type: 'approval.result', task_id: taskId, approved: false, reason: 'user denied' });
    const rejected = await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${taskId}`, { token: session.accessToken });
      return r.body.task.status === 'FAILED' ? r.body.task : null;
    });
    assert.equal(rejected.error.code, 'APPROVAL_REJECTED');
    assert.equal(rejected.approval.state, 'rejected');
    assert.equal(rejected.approval.reason, 'user denied');
    assert.equal(rejected.result.ok, false);
  } finally {
    await closeAll();
  }
});

test('device-reported failures (permission, restricted, timeout) fail the task with the device error code', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const codes = ['PERMISSION_DENIED', 'RESTRICTED_OPERATION', 'PATH_OUTSIDE_WORKSPACE', 'COMMAND_BLOCKED'];
    for (const code of codes) {
      const submit = await api(server.base, 'POST', '/v1/tasks', {
        token: session.accessToken,
        body: { device_id: device.deviceId, operation: 'terminal.exec', arguments: { command: 'x' } },
      });
      const taskId = submit.body.task.task_id;
      await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);
      device.send({ type: 'task.status', task_id: taskId, status: 'RUNNING' });
      device.send({ type: 'task.result', task_id: taskId, ok: false, error: { code, message: `failed with ${code}`, details: { tool: 'terminal.exec' } } });
      await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === taskId);
      const final = await api(server.base, 'GET', `/v1/tasks/${taskId}/result`, { token: session.accessToken });
      assert.equal(final.body.status, 'FAILED');
      assert.equal(final.body.error.code, code);
      assert.equal(final.body.error.details.tool, 'terminal.exec');
      assert.equal(final.body.ok, false);
    }

    // Device error with a CANCELLED code becomes status CANCELLED.
    const submit = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'test.run', arguments: {} },
    });
    const taskId = submit.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);
    device.send({ type: 'task.status', task_id: taskId, status: 'RUNNING' });
    device.send({ type: 'task.result', task_id: taskId, ok: false, error: { code: 'CANCELLED', message: 'killed' } });
    await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === taskId);
    const cancelled = await api(server.base, 'GET', `/v1/tasks/${taskId}/result`, { token: session.accessToken });
    assert.equal(cancelled.body.status, 'CANCELLED');
  } finally {
    await closeAll();
  }
});

test('cancelling queued, waiting and running tasks', async () => {
  const { server, device, session, relay, closeAll } = await setupPaired();
  try {
    // 1) Cancel a QUEUED task -> CANCELLED immediately + task.cancel frame.
    const q = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', arguments: {} },
    });
    const qId = q.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === qId);
    const c1 = await api(server.base, 'POST', `/v1/tasks/${qId}/cancel`, { token: session.accessToken });
    assert.equal(c1.status, 200);
    assert.equal(c1.body.already_terminal, false);
    assert.equal(c1.body.task.status, 'CANCELLED');
    assert.equal(c1.body.task.error.code, 'CANCELLED');
    const cancelFrame = await device.waitFor((m) => m.type === 'task.cancel' && m.task_id === qId);
    assert.equal(cancelFrame.reason, 'cancelled_by_client');
    // cancelling again is idempotent
    const c1again = await api(server.base, 'POST', `/v1/tasks/${qId}/cancel`, { token: session.accessToken });
    assert.equal(c1again.body.already_terminal, true);

    // 2) Cancel a WAITING_FOR_APPROVAL task.
    const w = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.write', arguments: {} },
    });
    const wId = w.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === wId);
    device.send({ type: 'approval.request', task_id: wId, approval: { permission_level: 2, category: 'file_edit', what: 'write' } });
    await waitUntil(async () => {
      const r = await api(server.base, 'GET', `/v1/tasks/${wId}`, { token: session.accessToken });
      return r.body.task.status === 'WAITING_FOR_APPROVAL';
    });
    const c2 = await api(server.base, 'POST', `/v1/tasks/${wId}/cancel`, { token: session.accessToken });
    assert.equal(c2.body.task.status, 'CANCELLED');

    // 3) Cancel a RUNNING task with the device online -> request forwarded, stays RUNNING until device confirms.
    const r = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'build.run', arguments: {}, timeout_ms: 60000 },
    });
    const rId = r.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === rId);
    device.send({ type: 'task.status', task_id: rId, status: 'RUNNING' });
    await waitUntil(async () => {
      const x = await api(server.base, 'GET', `/v1/tasks/${rId}`, { token: session.accessToken });
      return x.body.task.status === 'RUNNING';
    });
    const c3 = await api(server.base, 'POST', `/v1/tasks/${rId}/cancel`, { token: session.accessToken });
    assert.equal(c3.body.task.status, 'RUNNING');
    assert.ok(c3.body.task.cancel_requested_at);
    await device.waitFor((m) => m.type === 'task.cancel' && m.task_id === rId);
    device.send({ type: 'task.result', task_id: rId, ok: false, error: { code: 'CANCELLED', message: 'process terminated' } });
    await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === rId);
    const rFinal = await api(server.base, 'GET', `/v1/tasks/${rId}/result`, { token: session.accessToken });
    assert.equal(rFinal.body.status, 'CANCELLED');
    assert.equal(rFinal.body.cancel_requested, true);

    // 4) Cancel a RUNNING task with the device offline -> CANCELLED immediately.
    const o = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'build.run', arguments: {}, timeout_ms: 60000 },
    });
    const oId = o.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === oId);
    device.send({ type: 'task.status', task_id: oId, status: 'RUNNING' });
    await waitUntil(async () => {
      const x = await api(server.base, 'GET', `/v1/tasks/${oId}`, { token: session.accessToken });
      return x.body.task.status === 'RUNNING';
    });
    await device.close();
    await waitUntil(() => !relay.hub.isOnline(device.deviceId));
    const c4 = await api(server.base, 'POST', `/v1/tasks/${oId}/cancel`, { token: session.accessToken });
    assert.equal(c4.body.task.status, 'CANCELLED');
    assert.ok(c4.body.task.cancel_requested_at);
  } finally {
    await closeAll();
  }
});

test('sweeper expires stale tasks, force-cancels unacknowledged cancels and times out dead runners', async () => {
  const { server, device, session, relay, closeAll } = await setupPaired();
  try {
    // EXPIRED: queued task past its TTL.
    const e = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', arguments: {} },
    });
    const eId = e.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === eId);
    relay.store.state.tasks[eId]!.expires_at = new Date(Date.now() - 1000).toISOString();
    assert.equal(relay.tasks.sweep(), true);
    const eFinal = await api(server.base, 'GET', `/v1/tasks/${eId}/result`, { token: session.accessToken });
    assert.equal(eFinal.body.status, 'EXPIRED');
    assert.equal(eFinal.body.error.code, 'TASK_EXPIRED');

    // RUNNING cancel not acknowledged within grace period -> CANCELLED.
    const c = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'build.run', arguments: {}, timeout_ms: 60000 },
    });
    const cId = c.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === cId);
    device.send({ type: 'task.status', task_id: cId, status: 'RUNNING' });
    await waitUntil(async () => (await api(server.base, 'GET', `/v1/tasks/${cId}`, { token: session.accessToken })).body.task.status === 'RUNNING');
    await api(server.base, 'POST', `/v1/tasks/${cId}/cancel`, { token: session.accessToken });
    // Simulate the grace period having elapsed.
    relay.store.state.tasks[cId]!.cancel_requested_at = new Date(Date.now() - 60_000).toISOString();
    relay.tasks.sweep();
    const cFinal = await api(server.base, 'GET', `/v1/tasks/${cId}/result`, { token: session.accessToken });
    assert.equal(cFinal.body.status, 'CANCELLED');

    // RUNNING task past timeout + streaming grace -> FAILED DEVICE_TIMEOUT.
    const t = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'build.run', arguments: {}, timeout_ms: 1000 },
    });
    const tId = t.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === tId);
    device.send({ type: 'task.status', task_id: tId, status: 'RUNNING' });
    await waitUntil(async () => (await api(server.base, 'GET', `/v1/tasks/${tId}`, { token: session.accessToken })).body.task.status === 'RUNNING');
    relay.store.state.tasks[tId]!.started_at = new Date(Date.now() - 200_000).toISOString();
    relay.tasks.sweep();
    const tFinal = await api(server.base, 'GET', `/v1/tasks/${tId}/result`, { token: session.accessToken });
    assert.equal(tFinal.body.status, 'FAILED');
    assert.equal(tFinal.body.error.code, 'DEVICE_TIMEOUT');
  } finally {
    await closeAll();
  }
});

test('pending tasks are redelivered when the device reconnects; terminal ones are not', async () => {
  const { server, device, session, relay, closeAll } = await setupPaired();
  try {
    const a = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'reconnect-queued', device_id: device.deviceId, operation: 'fs.list', arguments: {} },
    });
    assert.equal(a.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-queued');

    const b = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'reconnect-approval', device_id: device.deviceId, operation: 'fs.write', arguments: { path: 'x.txt' } },
    });
    assert.equal(b.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-approval');
    device.send({ type: 'approval.request', task_id: 'reconnect-approval', approval: { permission_level: 2, category: 'file_edit', what: 'write x.txt' } });
    await waitUntil(async () => {
      const x = await api(server.base, 'GET', '/v1/tasks/reconnect-approval', { token: session.accessToken });
      return x.body.task.status === 'WAITING_FOR_APPROVAL';
    });

    const done = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'reconnect-done', device_id: device.deviceId, operation: 'fs.stat', arguments: {} },
    });
    assert.equal(done.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-done');
    device.send({ type: 'task.status', task_id: 'reconnect-done', status: 'RUNNING' });
    device.send({ type: 'task.result', task_id: 'reconnect-done', ok: true, output: {} });
    await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === 'reconnect-done');

    // While offline, new tasks are accepted but not delivered.
    await device.close();
    await waitUntil(() => !relay.hub.isOnline(device.deviceId));
    const offline = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'queued-while-offline', device_id: device.deviceId, operation: 'fs.list', arguments: {} },
    });
    assert.equal(offline.status, 202);
    assert.equal(offline.body.task.delivery_attempts, 0);

    // Reconnect: the relay re-authenticates and redelivers all non-terminal tasks.
    await device.connect({ hello: false });
    device.send({
      type: 'device.hello',
      name: 'Test Device',
      agent_version: '1.0.0',
      os: 'Windows 11',
      workspace: { name: 'test-workspace' },
      tools: [],
    });
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'queued-while-offline');
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-queued');
    const redelivered = await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-approval');
    assert.equal(redelivered.task.operation, 'fs.write');

    await new Promise((r) => setTimeout(r, 150));
    assert.equal(device.tryNext((m) => m.type === 'task.request' && m.task.task_id === 'reconnect-done'), null);

    // The approval prompt must be re-shown after redelivery.
    const approval = await waitUntil(async () => {
      const x = await api(server.base, 'GET', '/v1/tasks/reconnect-approval', { token: session.accessToken });
      return x.body.task.approval?.state === 'pending' ? x.body.task.approval : null;
    });
    assert.equal(approval.required, true);
    assert.equal(approval.what, 'write x.txt');
  } finally {
    await closeAll();
  }
});

test('AI WebSocket streams hello, device presence, task and approval events', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  const ai = new AiSocket(`${server.wsBase}/ws/ai`);
  try {
    await ai.connect(session.accessToken);
    const hello = await ai.waitFor((m) => m.type === 'hello');
    assert.equal(hello.session_id, session.sessionId);
    assert.equal(hello.device_id, device.deviceId);
    assert.equal(hello.device_online, true);
    assert.ok(hello.expires_at);
    const presence = await ai.waitFor((m) => m.type === 'device.connected');
    assert.equal(presence.device_id, device.deviceId);
    assert.equal(presence.online, true);

    ai.send({ type: 'ping' });
    const pong = await ai.waitFor((m) => m.type === 'pong');
    assert.ok(pong.ts);

    const submit = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.write', arguments: { path: 'a.txt', content: 'x' } },
    });
    const taskId = submit.body.task.task_id;
    const received = await ai.waitFor((m) => m.type === 'task.received' && m.task.task_id === taskId);
    assert.equal(received.task.status, 'QUEUED');

    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === taskId);
    device.send({ type: 'approval.request', task_id: taskId, approval: { permission_level: 2, category: 'file_edit', what: 'write a.txt' } });
    const approvalReq = await ai.waitFor((m) => m.type === 'approval.requested' && m.task_id === taskId);
    assert.equal(approvalReq.approval.state, 'pending');
    const waitingStatus = await ai.waitFor((m) => m.type === 'task.status' && m.task.task_id === taskId && m.task.status === 'WAITING_FOR_APPROVAL');
    assert.equal(waitingStatus.task.status, 'WAITING_FOR_APPROVAL');

    device.send({ type: 'approval.result', task_id: taskId, approved: true });
    const approvalDone = await ai.waitFor((m) => m.type === 'approval.completed' && m.task_id === taskId);
    assert.equal(approvalDone.approved, true);

    device.send({ type: 'task.status', task_id: taskId, status: 'RUNNING', stage: 'writing' });
    const running = await ai.waitFor((m) => m.type === 'task.status' && m.task.task_id === taskId && m.task.status === 'RUNNING');
    assert.equal(running.task.stage, 'writing');

    device.send({ type: 'task.progress', task_id: taskId, progress: 77, message: 'flushing' });
    const progress = await ai.waitFor((m) => m.type === 'task.progress' && m.task_id === taskId);
    assert.equal(progress.progress, 77);
    assert.equal(progress.message, 'flushing');

    device.send({ type: 'task.result', task_id: taskId, ok: true, output: { written: 1 } });
    const completed = await ai.waitFor((m) => m.type === 'task.completed' && m.task.task_id === taskId);
    assert.equal(completed.task.status, 'COMPLETED');
    assert.deepEqual(completed.task.result.output, { written: 1 });

    // Failed task streams task.failed.
    const failing = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.read', arguments: { path: 'missing.txt' } },
    });
    const failId = failing.body.task.task_id;
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === failId);
    device.send({ type: 'task.result', task_id: failId, ok: false, error: { code: 'FILE_NOT_FOUND', message: 'missing.txt does not exist' } });
    const failed = await ai.waitFor((m) => m.type === 'task.failed' && m.task.task_id === failId);
    assert.equal(failed.task.status, 'FAILED');
    assert.equal(failed.task.error.code, 'FILE_NOT_FOUND');

    // Cancelled task streams task.cancelled.
    const c = await api(server.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { device_id: device.deviceId, operation: 'fs.list', arguments: {} },
    });
    const cId = c.body.task.task_id;
    await api(server.base, 'POST', `/v1/tasks/${cId}/cancel`, { token: session.accessToken });
    const cancelled = await ai.waitFor((m) => m.type === 'task.cancelled' && m.task.task_id === cId);
    assert.equal(cancelled.task.status, 'CANCELLED');

    // Device disconnect streams device.disconnected.
    await device.close();
    const disconnected = await ai.waitFor((m) => m.type === 'device.disconnected');
    assert.equal(disconnected.online, false);
  } finally {
    await ai.close();
    await closeAll();
  }
});

test('AI WebSocket rejects bad tokens and emits session.revoked on revoke', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const bad = new AiSocket(`${server.wsBase}/ws/ai`);
    await bad.connect('bogus-token');
    const authErr = await bad.waitFor((m) => m.type === 'auth.error');
    assert.equal(authErr.error.code, 'INVALID_TOKEN');
    await waitUntil(async () => bad.closedInfo);
    assert.equal(bad.closedInfo!.code, 4001);

    const noAuth = new AiSocket(`${server.wsBase}/ws/ai`);
    await noAuth.connect();
    noAuth.send({ type: 'ping' });
    const unauth = await noAuth.waitFor((m) => m.type === 'auth.error');
    assert.equal(unauth.error.code, 'UNAUTHENTICATED');
    await waitUntil(async () => noAuth.closedInfo);
    assert.equal(noAuth.closedInfo!.code, 4001);

    // Header authentication works too.
    const headerSock = new NativeWebSocket(`${server.wsBase}/ws/ai`, { headers: { Authorization: `Bearer ${session.accessToken}` } } as any);
    const hello = await new Promise<any>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('header auth timeout')), 3000);
      headerSock.addEventListener('message', (ev: any) => {
        const msg = JSON.parse(typeof ev.data === 'string' ? ev.data : Buffer.from(ev.data).toString('utf8'));
        if (msg.type === 'hello') {
          clearTimeout(timer);
          resolve(msg);
        }
      });
      headerSock.addEventListener('error', () => reject(new Error('ws error')));
    });
    assert.equal(hello.session_id, session.sessionId);
    headerSock.close();

    // Revoking the session pushes session.revoked and closes the socket.
    const ai = new AiSocket(`${server.wsBase}/ws/ai`);
    await ai.connect(session.accessToken);
    await ai.waitFor((m) => m.type === 'hello');
    const revoke = await api(server.base, 'POST', `/v1/devices/${device.deviceId}/sessions/revoke`, {
      token: device.deviceToken,
      body: { session_id: session.sessionId },
    });
    assert.equal(revoke.status, 200);
    const ev = await ai.waitFor((m) => m.type === 'session.revoked');
    assert.equal(ev.session_id, session.sessionId);
    await waitUntil(async () => ai.closedInfo);
    assert.equal(ai.closedInfo!.code, 4004);
    await ai.close();
  } finally {
    await closeAll();
  }
});

test('device WebSocket rejects bad credentials and protocol misuse', async () => {
  const { server, device, closeAll } = await setupPaired();
  try {
    // Bad token
    {
      const ws: any = new NativeWebSocket(`${server.wsBase}/ws/device`);
      const messages: any[] = [];
      await new Promise<void>((resolve) => ws.addEventListener('open', () => resolve(), { once: true }));
      const closed = new Promise<any>((resolve) => ws.addEventListener('close', (ev: any) => resolve(ev)));
      ws.addEventListener('message', (ev: any) => messages.push(JSON.parse(String(ev.data))));
      ws.send(JSON.stringify({ type: 'auth', device_id: device.deviceId, device_token: 'wrong' }));
      const ev = await closed;
      assert.equal(ev.code, 4001);
      assert.equal(messages[0].type, 'auth.error');
      assert.equal(messages[0].error.code, 'INVALID_DEVICE_CREDENTIALS');
    }
    // Non-auth first message
    {
      const ws: any = new NativeWebSocket(`${server.wsBase}/ws/device`);
      await new Promise<void>((resolve) => ws.addEventListener('open', () => resolve(), { once: true }));
      const closed = new Promise<any>((resolve) => ws.addEventListener('close', (ev: any) => resolve(ev)));
      ws.send(JSON.stringify({ type: 'task.result', task_id: 'x', ok: true }));
      const ev = await closed;
      assert.equal(ev.code, 4001);
    }
    // Unknown device id
    {
      const ws: any = new NativeWebSocket(`${server.wsBase}/ws/device`);
      await new Promise<void>((resolve) => ws.addEventListener('open', () => resolve(), { once: true }));
      const closed = new Promise<any>((resolve) => ws.addEventListener('close', (ev: any) => resolve(ev)));
      ws.send(JSON.stringify({ type: 'auth', device_id: randomUUID(), device_token: 'whatever' }));
      const ev = await closed;
      assert.equal(ev.code, 4001);
    }

    // Garbage frames and unknown types produce structured errors without dropping a good connection.
    device.ws.send('not-json');
    const badJson = await device.waitFor((m) => m.type === 'error' && m.error.code === 'INVALID_JSON');
    assert.ok(badJson);
    device.send({ type: 'something.else' });
    const unknownType = await device.waitFor((m) => m.type === 'error' && m.error.code === 'UNKNOWN_MESSAGE_TYPE');
    assert.ok(unknownType);
    device.send({ type: 'ping' });
    const pong = await device.waitFor((m) => m.type === 'pong');
    assert.ok(pong.ts);
  } finally {
    await closeAll();
  }
});
