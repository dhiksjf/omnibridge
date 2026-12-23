import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { api, DeviceSim, pairDevice, startServer, waitUntil } from './helpers.js';

function tempStateFile(): { dir: string; file: string; cleanup: () => void } {
  const dir = mkdtempSync(join(tmpdir(), 'omni-relay-test-'));
  return {
    dir,
    file: join(dir, 'omni-state.json'),
    cleanup: () => rmSync(dir, { recursive: true, force: true }),
  };
}

test('relay state survives a restart: device, session, tasks and audit are reloaded', async () => {
  const tmp = tempStateFile();
  try {
    // ---- First boot --------------------------------------------------------
    const s1 = await startServer({ dataFile: tmp.file });
    const device = new DeviceSim(s1);
    const reg = await device.register();
    assert.equal(reg.status, 201);
    await device.connect({ hello: false });
    device.send({
      type: 'device.hello',
      name: 'Persistent Box',
      agent_version: '1.0.0',
      os: 'Windows 11',
      workspace: { name: 'proj' },
      permissions: { file_read: { enabled: true, level: 1 } },
      tools: [{ name: 'fs.list', category: 'file_read', level: 1 }],
    });
    // Wait until the relay has processed device.hello (reported tools are readable with the device token).
    await waitUntil(async () => {
      const r = await api(s1.base, 'GET', `/v1/devices/${device.deviceId}/tools`, { token: device.deviceToken });
      return r.status === 200 && r.body.source === 'device' && Array.isArray(r.body.tools) && r.body.tools.length === 1;
    });
    const session = await pairDevice(s1, device, 'persistent-ai');

    const submit = await api(s1.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'persist-queued', device_id: device.deviceId, operation: 'fs.list', arguments: { path: '.' } },
    });
    assert.equal(submit.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'persist-queued');

    const submit2 = await api(s1.base, 'POST', '/v1/tasks', {
      token: session.accessToken,
      body: { task_id: 'persist-done', device_id: device.deviceId, operation: 'fs.stat', arguments: { path: 'a' } },
    });
    assert.equal(submit2.status, 202);
    await device.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'persist-done');
    device.send({ type: 'task.status', task_id: 'persist-done', status: 'RUNNING' });
    device.send({ type: 'task.result', task_id: 'persist-done', ok: true, output: { size: 7 } });
    await device.waitFor((m) => m.type === 'task.result.ack' && m.task_id === 'persist-done');

    await s1.close();
    assert.ok(existsSync(tmp.file), 'state file must be written');

    const raw = readFileSync(tmp.file, 'utf8');
    assert.equal(raw.includes(session.accessToken), false, 'access token must never be persisted in plaintext');
    assert.equal(raw.includes(device.deviceToken), false, 'device token must never be persisted in plaintext');
    assert.equal(raw.includes(device.enrollmentKey), false, 'enrollment key must never reach the relay');
    const parsed = JSON.parse(raw);
    assert.equal(parsed.tasks['persist-done'].status, 'COMPLETED');
    assert.equal(parsed.tasks['persist-queued'].status, 'QUEUED');

    // ---- Second boot on the same file -------------------------------------
    const s2 = await startServer({ dataFile: tmp.file });
    try {
      const health = await api(s2.base, 'GET', '/health');
      assert.equal(health.body.devices_registered, 1);
      assert.equal(health.body.tasks_total, 2);

      // Session token from before the restart still works.
      const current = await api(s2.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
      assert.equal(current.status, 200);
      assert.equal(current.body.session.session_id, session.sessionId);

      // Completed tasks are still queryable with results.
      const done = await api(s2.base, 'GET', '/v1/tasks/persist-done/result', { token: session.accessToken });
      assert.equal(done.status, 200);
      assert.deepEqual(done.body.output, { size: 7 });

      // The device reconnects with the same device token; hello + queued task redelivery.
      const reconnect = new DeviceSim(s2);
      reconnect.deviceId = device.deviceId;
      reconnect.deviceToken = device.deviceToken;
      await reconnect.connect({ hello: false });
      reconnect.send({
        type: 'device.hello',
        name: 'Persistent Box',
        agent_version: '1.0.0',
        os: 'Windows 11',
        workspace: { name: 'proj' },
        tools: [{ name: 'fs.list' }],
      });
      const redelivered = await reconnect.waitFor((m) => m.type === 'task.request' && m.task.task_id === 'persist-queued');
      assert.equal(redelivered.task.operation, 'fs.list');
      await new Promise((r) => setTimeout(r, 100));
      assert.equal(reconnect.tryNext((m) => m.type === 'task.request' && m.task.task_id === 'persist-done'), null);

      // Audit trail persisted across the restart.
      const audit = await api(s2.base, 'GET', '/v1/audit?limit=500', { token: device.deviceToken });
      assert.equal(audit.status, 200);
      const events = audit.body.events.map((e: any) => e.event);
      for (const expected of ['device.registered', 'pairing.approved', 'session.created', 'task.created', 'task.completed']) {
        assert.ok(events.includes(expected), `audit missing ${expected}: ${events.join(',')}`);
      }

      // Devices are offline after a restart until they reconnect.
      await reconnect.close();
      await waitUntil(async () => (await api(s2.base, 'GET', '/health')).body.devices_online === 0);
    } finally {
      await s2.close();
    }
  } finally {
    tmp.cleanup();
  }
});

test('corrupt state file is quarantined and the relay starts with fresh state', async () => {
  const tmp = tempStateFile();
  try {
    writeFileSync(tmp.file, '{ this is not valid json', 'utf8');
    const server = await startServer({ dataFile: tmp.file });
    try {
      const health = await api(server.base, 'GET', '/health');
      assert.equal(health.status, 200);
      assert.equal(health.body.status, 'ok');
      assert.equal(health.body.devices_registered, 0);
      const files = readdirSync(tmp.dir);
      assert.ok(files.some((f) => f.startsWith('omni-state.json.corrupt-')), `expected corrupt backup, got ${files.join(',')}`);
      assert.equal(files.includes('omni-state.json'), false);
    } finally {
      await server.close();
    }
  } finally {
    tmp.cleanup();
  }
});

test('device re-enrollment after lost relay state replaces the device record cleanly', async () => {
  const tmp = stateFileHelper();
  // Boot 1: register device.
  const s1 = await startServer({ dataFile: tmp.file });
  const device = new DeviceSim(s1);
  const reg1 = await device.register();
  assert.equal(reg1.status, 201);
  const oldToken = device.deviceToken;
  await s1.close();

  // Relay state is wiped (ephemeral filesystem) while the device keeps its identity.
  rmSync(tmp.file, { force: true });
  tmp.cleanup();
  const tmp2 = stateFileHelper();
  try {
    const s2 = await startServer({ dataFile: tmp2.file });
    try {
      // Old token is unknown to the fresh relay.
      const stale = await api(s2.base, 'GET', `/v1/devices/${device.deviceId}/sessions`, { token: oldToken });
      assert.equal(stale.status, 401);
      assert.equal(stale.body.error.code, 'INVALID_TOKEN');

      // Same identity re-registers => 201 fresh enrollment, new token works.
      device.base = s2.base;
      device.wsBase = s2.wsBase;
      const reg2 = await device.register();
      assert.equal(reg2.status, 201);
      assert.equal(reg2.body.re_enrolled, false);
      assert.notEqual(device.deviceToken, oldToken);

      await device.connect();
      const session = await pairDevice(s2, device, 'ai-after-reset');
      const current = await api(s2.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
      assert.equal(current.status, 200);
      await device.close();
    } finally {
      await s2.close();
    }
  } finally {
    tmp2.cleanup();
  }
});

function stateFileHelper(): { file: string; cleanup: () => void } {
  const dir = mkdtempSync(join(tmpdir(), 'omni-relay-test-'));
  return {
    file: join(dir, 'omni-state.json'),
    cleanup: () => {
      try {
        rmSync(dir, { recursive: true, force: true });
      } catch {
        // ignore
      }
    },
  };
}
