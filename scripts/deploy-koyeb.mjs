#!/usr/bin/env node
// Creates (or locates) the OmniBridge relay on Koyeb through the REST API.
//
//   node scripts/deploy-koyeb.mjs
//
// Safety: this script only ever looks at the app named KOYEB_APP (default "omnibridge") and the
// single service named KOYEB_SERVICE (default "relay") inside it. Other apps and services in the
// account are never modified (they are not even listed except for the name lookup).
//
// Environment:
//   KOYEB_TOKEN        Koyeb API token (required unless KOYEB_TOKEN_FILE is set)
//   KOYEB_TOKEN_FILE   file whose first line is the API token
//   KOYEB_APP          app name           (default omnibridge)
//   KOYEB_SERVICE      service name       (default relay)
//   KOYEB_REPO         GitHub repository  (default github.com/dhiksjf/omnibridge)
//   KOYEB_BRANCH       branch             (default main)
//   KOYEB_DOCKERFILE   Dockerfile path    (default deployment/Dockerfile)
//   KOYEB_REGION       region             (default fra)
//   KOYEB_INSTANCE     instance type      (default free)
//   KOYEB_PORT         container port     (default 8000)
//   KOYEB_WAIT         "1" wait for the deployment to become healthy (default 1), "0" return immediately
//   KOYEB_TIMEOUT_MS   wait timeout in ms (default 900000)
//   KOYEB_EXPECT_SHA   if set, redeploy is skipped when the service's latest deployment already uses this sha
//
// Output: a single JSON object on stdout. Progress lines go to stderr.

import { readFileSync } from 'node:fs';

const API = 'https://app.koyeb.com/v1';
const APP_NAME = process.env.KOYEB_APP || 'omnibridge';
const SERVICE_NAME = process.env.KOYEB_SERVICE || 'relay';
const REPO = process.env.KOYEB_REPO || 'github.com/dhiksjf/omnibridge';
const BRANCH = process.env.KOYEB_BRANCH || 'main';
const DOCKERFILE = process.env.KOYEB_DOCKERFILE || 'deployment/Dockerfile';
const REGION = process.env.KOYEB_REGION || 'fra';
const INSTANCE = process.env.KOYEB_INSTANCE || 'free';
const PORT = Number.parseInt(process.env.KOYEB_PORT || '8000', 10);
const WAIT = (process.env.KOYEB_WAIT ?? '1') !== '0';
const TIMEOUT_MS = Number.parseInt(process.env.KOYEB_TIMEOUT_MS || '900000', 10);

function log(...args) {
  console.error('[deploy-koyeb]', ...args);
}

function readToken() {
  if (process.env.KOYEB_TOKEN) return process.env.KOYEB_TOKEN.trim();
  if (process.env.KOYEB_TOKEN_FILE) {
    const lines = readFileSync(process.env.KOYEB_TOKEN_FILE, 'utf8').split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
    if (lines.length > 0) return lines[0];
  }
  throw new Error('KOYEB_TOKEN or KOYEB_TOKEN_FILE is required');
}

const TOKEN = readToken();

async function api(method, path, body) {
  const res = await fetch(API + path, {
    method,
    headers: {
      Authorization: `Bearer ${TOKEN}`,
      Accept: 'application/json',
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* non-JSON error page */ }
  if (!res.ok) {
    const message = json?.message || json?.error?.message || text.slice(0, 400);
    const err = new Error(`Koyeb API ${method} ${path} -> HTTP ${res.status}: ${message}`);
    err.status = res.status;
    err.body = json;
    throw err;
  }
  return json;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function findApp() {
  // The list endpoint supports limit/offset; walk pages until the app is found or the list ends.
  let offset = 0;
  while (offset < 2000) {
    const res = await api('GET', `/apps?limit=50&offset=${offset}`);
    const apps = res?.apps ?? [];
    const hit = apps.find((a) => a.name === APP_NAME);
    if (hit) return hit;
    if (apps.length < 50) return null;
    offset += apps.length;
  }
  return null;
}

async function findService(appId) {
  let offset = 0;
  while (offset < 2000) {
    const res = await api('GET', `/services?app_id=${encodeURIComponent(appId)}&limit=50&offset=${offset}`);
    const services = res?.services ?? [];
    const hit = services.find((s) => s.name === SERVICE_NAME && s.app_id === appId);
    if (hit) return hit;
    if (services.length < 50) return null;
    offset += services.length;
  }
  return null;
}

function scoped(region) {
  return [`region:${region}`];
}

function buildDefinition() {
  const scope = scoped(REGION);
  return {
    name: SERVICE_NAME,
    type: 'WEB',
    git: {
      repository: REPO,
      branch: BRANCH,
      no_deploy_on_push: false,
      docker: { dockerfile: DOCKERFILE },
    },
    routes: [{ path: '/', port: PORT }],
    ports: [{ port: PORT, protocol: 'http' }],
    env: [
      { key: 'PORT', value: String(PORT), scopes: scope },
      { key: 'NODE_ENV', value: 'production', scopes: scope },
      { key: 'OMNI_DATA_DIR', value: '/data', scopes: scope },
      { key: 'LOG_LEVEL', value: 'info', scopes: scope },
    ],
    regions: [REGION],
    scalings: [{ min: 0, max: 1, scopes: scope }],
    instance_types: [{ type: INSTANCE, scopes: scope }],
    health_checks: [
      {
        http: { path: '/health', port: PORT },
        grace_period: 60,
        interval: 30,
        timeout: 10,
        restart_limit: 3,
      },
    ],
  };
}

async function waitForDeployment(deploymentId) {
  const started = Date.now();
  let lastStatus = '';
  while (Date.now() - started < TIMEOUT_MS) {
    const res = await api('GET', `/deployments/${deploymentId}`);
    const dep = res.deployment;
    const status = dep?.status ?? 'UNKNOWN';
    if (status !== lastStatus) {
      lastStatus = status;
      log(`deployment ${deploymentId} status: ${status}${dep?.messages?.length ? ' (' + dep.messages.join(' | ') + ')' : ''}`);
    }
    if (status === 'HEALTHY') return dep;
    if (['ERROR', 'STOPPED', 'CANCELED', 'TERMINATED'].includes(status)) {
      const err = new Error(`Deployment ${deploymentId} ended with status ${status}: ${(dep?.messages ?? []).join(' | ')}`);
      err.deployment = dep;
      throw err;
    }
    await sleep(5000);
  }
  throw new Error(`Timed out after ${TIMEOUT_MS} ms waiting for deployment ${deploymentId}`);
}

async function main() {
  // 1. App (create only if missing).
  let app = await findApp();
  let appCreated = false;
  if (!app) {
    log(`app "${APP_NAME}" not found, creating it`);
    const res = await api('POST', '/apps', { name: APP_NAME });
    app = res.app;
    appCreated = true;
  } else {
    log(`app "${APP_NAME}" exists (${app.id})`);
  }

  // 2. Service inside that app (create only if missing). Nothing else is touched.
  let service = await findService(app.id);
  let serviceCreated = false;
  if (!service) {
    log(`service "${SERVICE_NAME}" not found in app "${APP_NAME}", creating it`);
    let res;
    try {
      res = await api('POST', '/services', { app_id: app.id, definition: buildDefinition() });
    } catch (err) {
      // Some API revisions reject an explicit health_checks block; retry once without it.
      if (err.status === 400 && /health/i.test(String(err.message))) {
        log('retrying without explicit health_checks:', err.message);
        const def = buildDefinition();
        delete def.health_checks;
        res = await api('POST', '/services', { app_id: app.id, definition: def });
      } else {
        throw err;
      }
    }
    service = res.service;
    serviceCreated = true;
  } else {
    log(`service "${SERVICE_NAME}" exists (${service.id}, status ${service.status})`);
  }

  // 3. Wait for the latest deployment unless disabled.
  let deployment = null;
  const deploymentId = service.latest_deployment_id || service.active_deployment_id;
  if (deploymentId && WAIT) {
    deployment = await waitForDeployment(deploymentId);
  } else if (deploymentId) {
    deployment = (await api('GET', `/deployments/${deploymentId}`)).deployment;
  }

  // 4. Resolve the public URL from the app's auto-assigned domain.
  const appNow = (await api('GET', `/apps/${app.id}`)).app;
  const domains = Array.isArray(appNow?.domains) ? appNow.domains : appNow?.domains ? [appNow.domains] : [];
  const active = domains.find((d) => d.status === 'ACTIVE') || domains[0];
  const host = active?.name ? String(active.name) : null;

  const out = {
    app: { id: appNow.id, name: appNow.name, created: appCreated },
    service: {
      id: service.id,
      name: service.name,
      status: service.status,
      created: serviceCreated,
      latest_deployment_id: service.latest_deployment_id ?? deploymentId ?? null,
    },
    deployment: deployment
      ? { id: deployment.id, status: deployment.status, messages: deployment.messages ?? [] }
      : null,
    url: host ? `https://${host}` : null,
    health_url: host ? `https://${host}/health` : null,
  };
  console.log(JSON.stringify(out, null, 2));
}

main().catch((err) => {
  console.error('[deploy-koyeb] FAILED:', err.message);
  if (err.body) console.error('[deploy-koyeb] response body:', JSON.stringify(err.body).slice(0, 2000));
  process.exit(1);
});
