import { resolve } from 'node:path';
import { readFileSync } from 'node:fs';

export const RELAY_VERSION = '1.0.0';

export interface RelayConfig {
  port: number;
  host: string;
  /** Absolute path of the JSON state file, or null for pure in-memory storage. */
  dataFile: string | null;
  sessionTtlSeconds: number;
  pairingTtlSeconds: number;
  claimTtlSeconds: number;
  taskTtlDefaultMs: number;
  taskTtlMaxMs: number;
  taskMaxTimeoutMs: number;
  heartbeatIntervalMs: number;
  offlineAfterMs: number;
  cancelAckGraceMs: number;
  streamingGraceMs: number;
  logLevel: string;
  limits: {
    registrationPerHour: number;
    pairingSessionPerMinute: number;
    claimPerWindow: number;
    claimWindowMs: number;
    publicPerMinute: number;
    sessionPerMinute: number;
    devicePerMinute: number;
  };
  version: string;
}

function intEnv(env: NodeJS.ProcessEnv, key: string, fallback: number, min = 0, max = Number.MAX_SAFE_INTEGER): number {
  const raw = env[key];
  if (raw === undefined || raw === '') return fallback;
  const n = Number.parseInt(raw, 10);
  if (!Number.isFinite(n)) return fallback;
  return Math.min(max, Math.max(min, n));
}

export function loadConfig(env: NodeJS.ProcessEnv = process.env): RelayConfig {
  const dataDirRaw = env.OMNI_DATA_DIR ?? './data';
  const dataFile = dataDirRaw === 'memory' || dataDirRaw === '' ? null : resolve(dataDirRaw, 'omni-state.json');

  let version = RELAY_VERSION;
  try {
    const pkg = JSON.parse(readFileSync(new URL('../package.json', import.meta.url), 'utf8')) as { version?: string };
    if (pkg.version) version = pkg.version;
  } catch {
    // package.json is not readable from the bundled dist layout - keep constant.
  }

  return {
    port: intEnv(env, 'PORT', 8000, 1, 65535),
    host: env.HOST ?? '0.0.0.0',
    dataFile,
    sessionTtlSeconds: intEnv(env, 'SESSION_TTL_SECONDS', 86400, 60, 30 * 86400),
    pairingTtlSeconds: intEnv(env, 'PAIRING_TTL_SECONDS', 300, 30, 3600),
    claimTtlSeconds: intEnv(env, 'CLAIM_TTL_SECONDS', 300, 30, 3600),
    taskTtlDefaultMs: intEnv(env, 'TASK_TTL_DEFAULT_MS', 600_000, 5_000, 3_600_000),
    taskTtlMaxMs: intEnv(env, 'TASK_TTL_MAX_MS', 3_600_000, 5_000, 86_400_000),
    taskMaxTimeoutMs: intEnv(env, 'TASK_MAX_TIMEOUT_MS', 1_800_000, 1_000, 3_600_000),
    heartbeatIntervalMs: intEnv(env, 'HEARTBEAT_INTERVAL_MS', 20_000, 2_000, 120_000),
    offlineAfterMs: intEnv(env, 'OFFLINE_AFTER_MS', 75_000, 5_000, 600_000),
    cancelAckGraceMs: intEnv(env, 'CANCEL_ACK_GRACE_MS', 15_000, 1_000, 120_000),
    streamingGraceMs: intEnv(env, 'STREAMING_GRACE_MS', 90_000, 5_000, 600_000),
    logLevel: env.LOG_LEVEL ?? 'info',
    limits: {
      registrationPerHour: intEnv(env, 'RL_REGISTER_PER_HOUR', 30, 1, 10_000),
      pairingSessionPerMinute: intEnv(env, 'RL_PAIRING_SESSION_PER_MINUTE', 20, 1, 10_000),
      claimPerWindow: intEnv(env, 'RL_CLAIM_ATTEMPTS', 10, 1, 10_000),
      claimWindowMs: intEnv(env, 'RL_CLAIM_WINDOW_MS', 300_000, 1_000, 86_400_000),
      publicPerMinute: intEnv(env, 'RL_PUBLIC_PER_MINUTE', 600, 1, 100_000),
      sessionPerMinute: intEnv(env, 'RL_SESSION_PER_MINUTE', 600, 1, 100_000),
      devicePerMinute: intEnv(env, 'RL_DEVICE_PER_MINUTE', 600, 1, 100_000),
    },
    version,
  };
}
