import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { api, DeviceSim, pairDevice, setupPaired, startServer, waitUntil } from './helpers.js';

test('health endpoint reports ok and version', async () => {
  const server = await startServer();
  try {
    const res = await api(server.base, 'GET', '/health');
    assert.equal(res.status, 200);
    assert.equal(res.body.status, 'ok');
    assert.equal(res.body.service, 'omnibridge-relay');
    assert.equal(res.body.version, '1.0.0');
    assert.equal(res.body.protocol_version, '1.0');
    assert.equal(res.body.devices_online, 0);

    const root = await api(server.base, 'GET', '/');
    assert.equal(root.status, 200);
    assert.equal(root.body.service, 'omnibridge-relay');
  } finally {
    await server.close();
  }
});

test('unknown routes return structured 404', async () => {
  const server = await startServer();
  try {
    const res = await api(server.base, 'GET', '/v1/does-not-exist');
    assert.equal(res.status, 404);
    assert.equal(res.body.error.code, 'NOT_FOUND');
    assert.ok(res.body.request_id);
  } finally {
    await server.close();
  }
});

test('malformed JSON and schema violations return structured 400', async () => {
  const server = await startServer();
  try {
    const badJson = await api(server.base, 'POST', '/v1/devices/register', { rawBody: '{not json' });
    assert.equal(badJson.status, 400);
    assert.equal(badJson.body.error.code, 'INVALID_JSON');

    const missing = await api(server.base, 'POST', '/v1/devices/register', { body: { device_id: 'nope' } });
    assert.equal(missing.status, 400);
    assert.equal(missing.body.error.code, 'INVALID_REQUEST');
    assert.ok(Array.isArray(missing.body.error.details));

    const extra = await api(server.base, 'POST', '/v1/devices/register', {
      body: {
        device_id: randomUUID(),
        name: 'x',
        os: 'Windows',
        agent_version: '1.0.0',
        enrollment_hash: 'a'.repeat(64),
        injected: true,
      },
    });
    assert.equal(extra.status, 400);
    assert.equal(extra.body.error.code, 'INVALID_REQUEST');
  } finally {
    await server.close();
  }
});

test('device registration, conflict, re-enrollment and idempotent device ids', async () => {
  const server = await startServer();
  try {
    const dev = new DeviceSim(server);
    const first = await dev.register();
    assert.equal(first.status, 201);
    assert.equal(first.body.device_id, dev.deviceId);
    assert.ok(typeof first.body.device_token === 'string' && first.body.device_token.length >= 40);
    assert.equal(first.body.re_enrolled, false);

    // Same device_id, different enrollment key => 409
    const attacker = new DeviceSim(server);
    attacker.deviceId = dev.deviceId;
    const conflict = await attacker.register();
    assert.equal(conflict.status, 409);
    assert.equal(conflict.body.error.code, 'DEVICE_ID_CONFLICT');

    // Same identity re-enrolls: 200 with a fresh token
    await dev.connect();
    const session = await pairDevice(server, dev, 'ai-client-1');
    const reEnroll = await dev.register();
    assert.equal(reEnroll.status, 200);
    assert.equal(reEnroll.body.re_enrolled, true);
    assert.notEqual(reEnroll.body.device_token, first.body.device_token);
    assert.ok(reEnroll.body.revoked_session_ids.includes(session.sessionId));

    // Old session token no longer works
    const old = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(old.status, 401);
    assert.equal(old.body.error.code, 'SESSION_REVOKED');

    // Old device token no longer works
    const oldDev = await api(server.base, 'POST', '/v1/pairing/sessions', { token: first.body.device_token });
    assert.equal(oldDev.status, 401);
    assert.equal(oldDev.body.error.code, 'INVALID_TOKEN');

    await dev.close();
  } finally {
    await server.close();
  }
});

test('unauthenticated and invalid tokens are rejected with specific codes', async () => {
  const server = await startServer();
  try {
    const noAuth = await api(server.base, 'GET', '/v1/tools');
    assert.equal(noAuth.status, 401);
    assert.equal(noAuth.body.error.code, 'UNAUTHENTICATED');

    const badAuth = await api(server.base, 'GET', '/v1/tools', { token: 'not-a-real-token' });
    assert.equal(badAuth.status, 401);
    assert.equal(badAuth.body.error.code, 'INVALID_TOKEN');

    const badDevice = await api(server.base, 'POST', '/v1/pairing/sessions', { token: 'nope' });
    assert.equal(badDevice.status, 401);
    assert.equal(badDevice.body.error.code, 'INVALID_TOKEN');

    const badRegister = await api(server.base, 'POST', '/v1/devices/register', {
      body: { device_id: 'not-a-uuid', name: 'x', os: 'Windows', agent_version: '1.0.0', enrollment_hash: 'b'.repeat(64) },
    });
    assert.equal(badRegister.status, 400);
    assert.equal(badRegister.body.error.code, 'INVALID_REQUEST');
  } finally {
    await server.close();
  }
});

test('device status, tool discovery and scope isolation', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const tool = {
      name: 'fs.list',
      title: 'List directory',
      description: 'List files',
      category: 'file_read',
      level: 1,
      input_schema: { type: 'object', properties: { path: { type: 'string' } } },
    };
    device.send({ type: 'device.hello', name: 'Mo Workstation', agent_version: '1.0.0', os: 'Windows 11', workspace: { name: 'project-x' }, tools: [tool], permissions: { file_read: { enabled: true, level: 1 } } });
    await waitUntil(async () => {
      const res = await api(server.base, 'GET', `/v1/devices/${device.deviceId}`, { token: session.accessToken });
      return res.body?.device?.name === 'Mo Workstation' && res.body?.device?.online === true;
    });

    const status = await api(server.base, 'GET', `/v1/devices/${device.deviceId}`, { token: session.accessToken });
    assert.equal(status.status, 200);
    assert.equal(status.body.device.online, true);
    assert.equal(status.body.device.workspace.name, 'project-x');
    assert.equal(status.body.device.tools_count, 1);
    assert.equal(status.body.device.permissions.file_read.enabled, true);

    const list = await api(server.base, 'GET', '/v1/devices', { token: session.accessToken });
    assert.equal(list.status, 200);
    assert.equal(list.body.devices.length, 1);
    assert.equal(list.body.devices[0].device_id, device.deviceId);

    const tools = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/tools`, { token: session.accessToken });
    assert.equal(tools.status, 200);
    assert.equal(tools.body.source, 'device');
    assert.equal(tools.body.tools[0].name, 'fs.list');

    // Device token may also fetch (only) its own tools.
    const toolsByDevice = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/tools`, { token: device.deviceToken });
    assert.equal(toolsByDevice.status, 200);

    const otherId = randomUUID();
    const forbidden = await api(server.base, 'GET', `/v1/devices/${otherId}`, { token: session.accessToken });
    assert.equal(forbidden.status, 403);
    assert.equal(forbidden.body.error.code, 'FORBIDDEN_DEVICE');

    const forbiddenTools = await api(server.base, 'GET', `/v1/devices/${otherId}/tools`, { token: session.accessToken });
    assert.equal(forbiddenTools.status, 403);

    const canonical = await api(server.base, 'GET', '/v1/tools', { token: session.accessToken });
    assert.equal(canonical.status, 200);
    assert.equal(canonical.body.protocol_version, '1.0');
    assert.ok(canonical.body.tools.length >= 20);
    assert.ok(canonical.body.tools.some((t: any) => t.name === 'terminal.exec'));
    assert.ok(canonical.body.permission_categories.some((c: any) => c.id === 'system_config' && c.default_level === 3));
  } finally {
    await closeAll();
  }
});

test('device sessions list, single revoke and revoke-all', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const sessions = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/sessions`, { token: device.deviceToken });
    assert.equal(sessions.status, 200);
    assert.equal(sessions.body.sessions.length, 1);
    assert.equal(sessions.body.sessions[0].session_id, session.sessionId);
    assert.equal(sessions.body.sessions[0].active, true);
    assert.equal(sessions.body.sessions[0].access_token, undefined);

    // Second session
    const second = await pairDevice(server, device, 'ai-client-2');
    const current = await api(server.base, 'GET', '/v1/sessions/current', { token: second.accessToken });
    assert.equal(current.status, 200);
    assert.equal(current.body.session.client_name, 'ai-client-2');

    const revokeOne = await api(server.base, 'POST', `/v1/devices/${device.deviceId}/sessions/revoke`, {
      token: device.deviceToken,
      body: { session_id: session.sessionId },
    });
    assert.equal(revokeOne.status, 200);
    assert.deepEqual(revokeOne.body.revoked_session_ids, [session.sessionId]);

    const revoked = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(revoked.status, 401);
    assert.equal(revoked.body.error.code, 'SESSION_REVOKED');

    const stillOk = await api(server.base, 'GET', '/v1/sessions/current', { token: second.accessToken });
    assert.equal(stillOk.status, 200);

    // Self-revoke
    const self = await api(server.base, 'POST', '/v1/sessions/current/revoke', { token: second.accessToken });
    assert.equal(self.status, 200);
    assert.equal(self.body.revoked, true);
    const afterSelf = await api(server.base, 'GET', '/v1/sessions/current', { token: second.accessToken });
    assert.equal(afterSelf.status, 401);
    assert.equal(afterSelf.body.error.code, 'SESSION_REVOKED');

    // Device token cannot manage another device
    const wrong = await api(server.base, 'GET', `/v1/devices/${randomUUID()}/sessions`, { token: device.deviceToken });
    assert.equal(wrong.status, 403);
  } finally {
    await closeAll();
  }
});

test('token rotation issues a new device token and revokes sessions by default', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const rotate = await api(server.base, 'POST', '/v1/devices/token/rotate', { token: device.deviceToken, body: {} });
    assert.equal(rotate.status, 200);
    assert.ok(rotate.body.device_token && rotate.body.device_token !== device.deviceToken);
    assert.deepEqual(rotate.body.revoked_session_ids, [session.sessionId]);

    const oldToken = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/sessions`, { token: device.deviceToken });
    assert.equal(oldToken.status, 401);

    const newToken = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/sessions`, { token: rotate.body.device_token });
    assert.equal(newToken.status, 200);
    assert.equal(newToken.body.sessions[0].active, false);

    const revoked = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(revoked.status, 401);
    assert.equal(revoked.body.error.code, 'SESSION_REVOKED');

    // Rotation can keep sessions alive when explicitly requested
    device.deviceToken = rotate.body.device_token;
    const second = await pairDevice(server, device, 'keep-me');
    const rotate2 = await api(server.base, 'POST', '/v1/devices/token/rotate', { token: device.deviceToken, body: { revoke_sessions: false } });
    assert.equal(rotate2.status, 200);
    assert.deepEqual(rotate2.body.revoked_session_ids, []);
    const alive = await api(server.base, 'GET', '/v1/sessions/current', { token: second.accessToken });
    assert.equal(alive.status, 200);
  } finally {
    await closeAll();
  }
});

test('token revocation deletes the device and all sessions', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const res = await api(server.base, 'POST', '/v1/devices/token/revoke', { token: device.deviceToken });
    assert.equal(res.status, 200);
    assert.equal(res.body.revoked, true);
    assert.deepEqual(res.body.revoked_session_ids, [session.sessionId]);

    const gone = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(gone.status, 401);

    const reg = await device.register();
    assert.equal(reg.status, 201);
    assert.equal(reg.body.re_enrolled, false);
    assert.equal(reg.body.device_id, device.deviceId);
  } finally {
    await closeAll();
  }
});

test('rate limits return 429 with Retry-After', async () => {
  const server = await startServer({
    limits: {
      registrationPerHour: 2,
      pairingSessionPerMinute: 1000,
      claimPerWindow: 2,
      claimWindowMs: 60_000,
      publicPerMinute: 100000,
      sessionPerMinute: 100000,
      devicePerMinute: 100000,
    },
  });
  try {
    const dev = new DeviceSim(server);
    await dev.register();
    await dev.connect();

    for (let i = 0; i < 2; i += 1) {
      const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: 'AAAA-AAAA', client_name: 'x' } });
      assert.equal(claim.status, 404);
    }
    const limited = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: 'AAAA-AAAA', client_name: 'x' } });
    assert.equal(limited.status, 429);
    assert.equal(limited.body.error.code, 'RATE_LIMITED');
    assert.ok(Number(limited.headers.get('retry-after')) >= 1);

    // Registration bucket: 2 allowed in the hour (dev + second), the third is limited.
    const second = new DeviceSim(server);
    const secondRes = await second.register();
    assert.equal(secondRes.status, 201);
    const third = new DeviceSim(server);
    const r = await third.register();
    assert.equal(r.status, 429);
    assert.equal(r.body.error.code, 'RATE_LIMITED');
    await dev.close();
  } finally {
    await server.close();
  }
});

test('device REST disconnect closes the socket and revokes sessions', async () => {
  const { server, device, session, closeAll } = await setupPaired();
  try {
    const res = await api(server.base, 'POST', `/v1/devices/${device.deviceId}/disconnect`, {
      token: device.deviceToken,
      body: { revoke_sessions: true },
    });
    assert.equal(res.status, 200);
    assert.equal(res.body.disconnected, true);
    assert.equal(res.body.was_online, true);
    assert.deepEqual(res.body.revoked_session_ids, [session.sessionId]);

    const closed = await waitUntil(async () => device.closedInfo);
    assert.equal(closed.code, 1000);

    const sess = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(sess.status, 401);
    assert.equal(sess.body.error.code, 'SESSION_REVOKED');

    const status = await api(server.base, 'GET', '/health');
    assert.equal(status.body.devices_online, 0);
  } finally {
    await closeAll();
  }
});
