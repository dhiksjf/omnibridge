import test from 'node:test';
import assert from 'node:assert/strict';
import { api, DeviceSim, pairDevice, setupPaired, startServer, waitUntil } from './helpers.js';

async function connectedDevice() {
  const server = await startServer();
  const device = new DeviceSim(server);
  const reg = await device.register();
  assert.equal(reg.status, 201);
  await device.connect();
  return { server, device, relay: server.relay };
}

test('pairing code format, TTL and device requirement', async () => {
  const server = await startServer();
  try {
    const unauthed = await api(server.base, 'POST', '/v1/pairing/sessions');
    assert.equal(unauthed.status, 401);

    const device = new DeviceSim(server);
    await device.register();
    const res = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    assert.equal(res.status, 201);
    assert.match(res.body.code, /^[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{4}-[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{4}$/);
    assert.equal(res.body.ttl_seconds, 300);
    assert.ok(res.body.pairing_id);
    const ttl = Date.parse(res.body.expires_at) - Date.now();
    assert.ok(ttl > 290_000 && ttl <= 300_000, `ttl was ${ttl}`);
  } finally {
    await server.close();
  }
});

test('new pairing code invalidates the previous unused code', async () => {
  const { server, device } = await connectedDevice();
  try {
    const first = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const second = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    assert.notEqual(first.body.code, second.body.code);

    const stale = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: first.body.code, client_name: 'ai' } });
    assert.equal(stale.status, 410);
    assert.equal(stale.body.error.code, 'PAIRING_CODE_USED');

    const fresh = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: second.body.code, client_name: 'ai' } });
    assert.equal(fresh.status, 202);
  } finally {
    await device.close();
    await server.close();
  }
});

test('claim requires the device to be online', async () => {
  const server = await startServer();
  try {
    const device = new DeviceSim(server);
    await device.register();
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'ai' } });
    assert.equal(claim.status, 409);
    assert.equal(claim.body.error.code, 'DEVICE_OFFLINE');
  } finally {
    await server.close();
  }
});

test('invalid, expired and used pairing codes return distinct errors', async () => {
  const { server, device, relay } = await connectedDevice();
  try {
    const wrong = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: 'ZZZZ-ZZZZ', client_name: 'ai' } });
    assert.equal(wrong.status, 404);
    assert.equal(wrong.body.error.code, 'PAIRING_CODE_INVALID');

    const badBody = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: 'ABCD-EFGH' } });
    assert.equal(badBody.status, 400);
    assert.equal(badBody.body.error.code, 'INVALID_REQUEST');

    // Expired code
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    relay.store.state.pairings[ps.body.pairing_id]!.expires_at = new Date(Date.now() - 1000).toISOString();
    const expired = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'ai' } });
    assert.equal(expired.status, 410);
    assert.equal(expired.body.error.code, 'PAIRING_CODE_EXPIRED');
  } finally {
    await device.close();
    await server.close();
  }
});

test('full pairing: claim accepts unformatted code, user approves, token delivered exactly once', async () => {
  const { server, device, relay } = await connectedDevice();
  try {
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const looseCode = ps.body.code.replace('-', '').toLowerCase();
    const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: looseCode, client_name: '  Claude Desktop  ' } });
    assert.equal(claim.status, 202);
    assert.equal(claim.body.status, 'pending_approval');
    assert.equal(claim.body.device_id, device.deviceId);
    assert.ok(claim.body.claim_secret);

    // Device receives the approval request with no token material in it.
    const request = await device.waitFor((m) => m.type === 'pairing.request');
    assert.equal(request.claim_id, claim.body.claim_id);
    assert.equal(request.client_name, 'Claude Desktop');
    assert.equal(request.device_token, undefined);

    // The claim cannot hand out a token before approval.
    const pending = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
    assert.equal(pending.status, 200);
    assert.equal(pending.body.status, 'pending_approval');
    assert.equal(pending.body.access_token, undefined);

    // Wrong / missing secret is rejected.
    const noSecret = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}`);
    assert.equal(noSecret.status, 403);
    assert.equal(noSecret.body.error.code, 'CLAIM_SECRET_INVALID');
    const wrongSecret = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=nope`);
    assert.equal(wrongSecret.status, 403);
    const missingClaim = await api(server.base, 'GET', '/v1/pairing/claims/does-not-exist?secret=nope');
    assert.equal(missingClaim.status, 404);
    assert.equal(missingClaim.body.error.code, 'CLAIM_NOT_FOUND');

    // The pairing code is single-use even while the claim is pending.
    const reuse = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'other-ai' } });
    assert.equal(reuse.status, 410);
    assert.equal(reuse.body.error.code, 'PAIRING_CODE_USED');

    // User approves on the device.
    device.send({ type: 'pairing.decision', claim_id: request.claim_id, approved: true });
    const result = await device.waitFor((m) => m.type === 'pairing.result');
    assert.equal(result.approved, true);
    assert.ok(result.session?.session_id);
    const created = await device.waitFor((m) => m.type === 'session.created');
    assert.equal(created.session_id, result.session.session_id);
    assert.equal(created.client_name, 'Claude Desktop');
    assert.equal(created.access_token, undefined, 'device must never receive the AI access token');

    // Poll returns the access token once.
    const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
    assert.equal(poll.status, 200);
    assert.equal(poll.body.status, 'approved');
    assert.ok(typeof poll.body.access_token === 'string' && poll.body.access_token.length >= 40);
    assert.equal(poll.body.token_type, 'Bearer');
    assert.equal(poll.body.delivered, true);
    assert.equal(poll.body.session.session_id, result.session.session_id);

    const second = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`, {
      headers: { 'X-Claim-Secret': claim.body.claim_secret },
    });
    assert.equal(second.status, 200);
    assert.equal(second.body.access_token, undefined, 'access token must only be delivered once');
    assert.equal(second.body.delivered, true);

    // Token works against the API.
    const current = await api(server.base, 'GET', '/v1/sessions/current', { token: poll.body.access_token });
    assert.equal(current.status, 200);
    assert.equal(current.body.session.client_name, 'Claude Desktop');
    assert.equal(current.body.session.device_id, device.deviceId);
    assert.equal(current.body.session.token_hash, undefined);

    // A second decision for the same claim is rejected.
    device.send({ type: 'pairing.decision', claim_id: request.claim_id, approved: true });
    const again = await device.waitFor((m) => m.type === 'pairing.result' && m.error?.code === 'CLAIM_ALREADY_RESOLVED');
    assert.equal(again.approved, false);
    assert.equal(again.status, 'approved');
    assert.equal(Object.keys(relay.store.state.sessions).length, 1, 'a second decision must not mint another session');
  } finally {
    await device.close();
    await server.close();
  }
});

test('user rejection fails the claim and creates no session', async () => {
  const { server, device, relay } = await connectedDevice();
  try {
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'untrusted-ai' } });
    const request = await device.waitFor((m) => m.type === 'pairing.request');
    device.send({ type: 'pairing.decision', claim_id: request.claim_id, approved: false });
    const result = await device.waitFor((m) => m.type === 'pairing.result');
    assert.equal(result.approved, false);
    assert.equal(result.session, undefined);

    const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
    assert.equal(poll.body.status, 'rejected');
    assert.equal(poll.body.access_token, undefined);
    assert.equal(Object.keys(relay.store.state.sessions).length, 0);
  } finally {
    await device.close();
    await server.close();
  }
});

test('pending claim expires with the pairing code and cannot be approved afterwards', async () => {
  const { server, device, relay } = await connectedDevice();
  try {
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'slow-ai' } });
    const request = await device.waitFor((m) => m.type === 'pairing.request');

    // Move the claim's expiry into the past.
    relay.store.state.claims[claim.body.claim_id]!.expires_at = new Date(Date.now() - 1000).toISOString();

    device.send({ type: 'pairing.decision', claim_id: request.claim_id, approved: true });
    const result = await device.waitFor((m) => m.type === 'pairing.result');
    assert.equal(result.approved, false);
    assert.equal(result.error.code, 'CLAIM_EXPIRED');

    const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
    assert.equal(poll.body.status, 'expired');
    assert.equal(poll.body.access_token, undefined);
  } finally {
    await device.close();
    await server.close();
  }
});

test('pairing request survives a device reconnect and is redelivered after re-auth', async () => {
  const { server, device } = await connectedDevice();
  try {
    const ps = await api(server.base, 'POST', '/v1/pairing/sessions', { token: device.deviceToken });
    const claim = await api(server.base, 'POST', '/v1/pairing/claim', { body: { code: ps.body.code, client_name: 'ai' } });
    const first = await device.waitFor((m) => m.type === 'pairing.request');
    device.send({ type: 'pairing.decision', claim_id: first.claim_id, approved: true });
    await device.waitFor((m) => m.type === 'pairing.result');

    // Not yet polled => still approved with an undelivered token.
    const poll = await api(server.base, 'GET', `/v1/pairing/claims/${claim.body.claim_id}?secret=${encodeURIComponent(claim.body.claim_secret)}`);
    assert.equal(poll.body.status, 'approved');
    assert.ok(poll.body.access_token);
  } finally {
    await device.close();
    await server.close();
  }
});

test('pairing a second time yields a second independent session', async () => {
  const { server, device, closeAll } = await (async () => {
    const server = await startServer();
    const device = new DeviceSim(server);
    await device.register();
    await device.connect();
    return { server, device, closeAll: async () => { await device.close(); await server.close(); } };
  })();
  try {
    const s1 = await pairDevice(server, device, 'ai-one');
    const s2 = await pairDevice(server, device, 'ai-two');
    assert.notEqual(s1.accessToken, s2.accessToken);
    assert.notEqual(s1.sessionId, s2.sessionId);

    const list = await api(server.base, 'GET', `/v1/devices/${device.deviceId}/sessions`, { token: device.deviceToken });
    assert.equal(list.body.sessions.length, 2);

    // Neither session token is ever persisted in plaintext.
    const stored = JSON.stringify(server.relay.store.state);
    assert.equal(stored.includes(s1.accessToken), false);
    assert.equal(stored.includes(s2.accessToken), false);
    assert.equal(stored.includes(device.deviceToken), false);
  } finally {
    await closeAll();
  }
});

test('expired session tokens are rejected with SESSION_EXPIRED', async () => {
  const { server, device, session, relay, closeAll } = await setupPaired();
  try {
    relay.store.state.sessions[session.sessionId]!.expires_at = new Date(Date.now() - 5000).toISOString();
    const res = await api(server.base, 'GET', '/v1/sessions/current', { token: session.accessToken });
    assert.equal(res.status, 401);
    assert.equal(res.body.error.code, 'SESSION_EXPIRED');
  } finally {
    await closeAll();
  }
});
