import type { RelayConfig } from '../config.js';
import { ApiError, ErrorCodes } from '../errors.js';
import { toolByName } from '../catalog.js';
import type { RelayStore } from '../store.js';
import type {
  ApprovalInfo,
  SessionRecord,
  TaskError,
  TaskRecord,
  TaskResult,
  TaskStatus,
} from '../types.js';
import { TERMINAL_STATUSES } from '../types.js';
import { uuid } from '../util/crypto.js';

export interface TaskTransports {
  sendToDevice(deviceId: string, message: Record<string, unknown>): boolean;
  emitToSession(sessionId: string, event: Record<string, unknown>): void;
  emitToDeviceSessions(deviceId: string, event: Record<string, unknown>): void;
  isDeviceOnline(deviceId: string): boolean;
}

export interface CreateTaskInput {
  task_id?: string;
  device_id: string;
  operation: string;
  arguments?: Record<string, unknown>;
  workspace?: string | null;
  timeout_ms?: number;
  ttl_ms?: number;
  expected_output?: string | null;
  reason?: string | null;
  approval_required?: boolean;
}

export interface DeviceTaskView {
  task_id: string;
  device_id: string;
  client_name: string;
  operation: string;
  arguments: Record<string, unknown>;
  workspace: string | null;
  timeout_ms: number;
  ttl_ms: number;
  reason: string | null;
  expected_output: string | null;
  approval_required: boolean;
  created_at: string;
  expires_at: string;
}

const TASK_ID_RE = /^[A-Za-z0-9._:-]{1,128}$/;

function isoNow(): string {
  return new Date().toISOString();
}

function clamp(n: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, n));
}

function asString(v: unknown, max: number): string | null {
  return typeof v === 'string' ? v.slice(0, max) : null;
}

function normalizeTaskError(raw: unknown, fallbackCode = 'DEVICE_ERROR', fallbackMessage = 'The device reported a failure without details.'): TaskError {
  if (raw && typeof raw === 'object') {
    const obj = raw as Record<string, unknown>;
    const code = typeof obj.code === 'string' && obj.code.length > 0 ? obj.code.slice(0, 64) : fallbackCode;
    const message = typeof obj.message === 'string' && obj.message.length > 0 ? obj.message.slice(0, 2000) : fallbackMessage;
    const out: TaskError = { code, message };
    if (obj.details !== undefined) out.details = obj.details;
    return out;
  }
  if (typeof raw === 'string' && raw.length > 0) return { code: fallbackCode, message: raw.slice(0, 2000) };
  return { code: fallbackCode, message: fallbackMessage };
}

export class TaskManager {
  private readonly store: RelayStore;
  private readonly config: RelayConfig;
  private readonly transports: TaskTransports;

  constructor(store: RelayStore, config: RelayConfig, transports: TaskTransports) {
    this.store = store;
    this.config = config;
    this.transports = transports;
  }

  // ------------------------------------------------------------------ create

  createTask(session: SessionRecord, input: CreateTaskInput): { task: TaskRecord; created: boolean } {
    const state = this.store.state;
    const device = state.devices[input.device_id];
    if (!device) {
      throw new ApiError(404, ErrorCodes.DEVICE_NOT_FOUND, `Device '${input.device_id}' is not registered with this relay.`);
    }
    if (input.device_id !== session.device_id) {
      throw new ApiError(403, ErrorCodes.FORBIDDEN_DEVICE, 'This session is not paired with that device. A session can only control the device it was paired with.');
    }

    const op = input.operation;
    const knownTool = toolByName.has(op) || device.tools.some((t) => t.name === op);
    if (!knownTool) {
      throw new ApiError(422, ErrorCodes.UNKNOWN_OPERATION, `Operation '${op}' is not part of the OmniBridge tool catalog.`, {
        hint: `Call GET /v1/devices/${input.device_id}/tools to discover available operations.`,
      });
    }

    const taskId = input.task_id ?? uuid();
    if (!TASK_ID_RE.test(taskId)) {
      throw new ApiError(400, ErrorCodes.INVALID_REQUEST, 'task_id must match ^[A-Za-z0-9._:-]{1,128}$');
    }

    const existing = state.tasks[taskId];
    if (existing) {
      if (existing.session_id !== session.session_id) {
        throw new ApiError(409, ErrorCodes.TASK_ID_CONFLICT, `task_id '${taskId}' is already used by another session. Choose a different task_id.`);
      }
      // Idempotent replay: return the existing task untouched. Re-delivery happens
      // only when the task is still pending at device (re)connect.
      return { task: existing, created: false };
    }

    const timeoutMs = clamp(Math.trunc(input.timeout_ms ?? 120_000), 1_000, this.config.taskMaxTimeoutMs);
    const ttlMs = clamp(Math.trunc(input.ttl_ms ?? this.config.taskTtlDefaultMs), 5_000, this.config.taskTtlMaxMs);
    const nowMs = Date.now();
    const now = new Date(nowMs).toISOString();

    const task: TaskRecord = {
      task_id: taskId,
      device_id: input.device_id,
      session_id: session.session_id,
      client_name: session.client_name,
      operation: op,
      arguments: input.arguments && typeof input.arguments === 'object' ? input.arguments : {},
      workspace: input.workspace ?? null,
      timeout_ms: timeoutMs,
      ttl_ms: ttlMs,
      reason: input.reason ?? null,
      expected_output: input.expected_output ?? null,
      approval_required: input.approval_required === true,
      status: 'QUEUED',
      progress: null,
      progress_message: null,
      stage: null,
      approval: null,
      result: null,
      error: null,
      created_at: now,
      updated_at: now,
      started_at: null,
      completed_at: null,
      expires_at: new Date(nowMs + ttlMs).toISOString(),
      cancel_requested_at: null,
      delivery_attempts: 0,
      last_delivered_at: null,
    };

    state.tasks[taskId] = task;
    this.store.audit({
      event: 'task.created',
      actor: 'session',
      device_id: task.device_id,
      session_id: session.session_id,
      client_name: session.client_name,
      task_id: task.task_id,
      detail: { operation: task.operation, timeout_ms: task.timeout_ms, ttl_ms: task.ttl_ms, approval_required: task.approval_required },
    });
    this.store.persist();
    this.transports.emitToSession(task.session_id, { type: 'task.received', task });
    this.deliverTask(task);
    return { task, created: true };
  }

  getTask(taskId: string): TaskRecord | undefined {
    return this.store.state.tasks[taskId];
  }

  listTasks(session: SessionRecord, filter: { status?: string; limit: number; offset: number }): { tasks: TaskRecord[]; total: number } {
    let tasks = Object.values(this.store.state.tasks).filter((t) => t.session_id === session.session_id);
    if (filter.status) tasks = tasks.filter((t) => t.status === filter.status);
    tasks.sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at));
    const total = tasks.length;
    return { tasks: tasks.slice(filter.offset, filter.offset + filter.limit), total };
  }

  // ---------------------------------------------------------------- delivery

  deliverTask(task: TaskRecord): boolean {
    if (TERMINAL_STATUSES.has(task.status)) return false;
    const payload: DeviceTaskView = {
      task_id: task.task_id,
      device_id: task.device_id,
      client_name: task.client_name,
      operation: task.operation,
      arguments: task.arguments,
      workspace: task.workspace,
      timeout_ms: task.timeout_ms,
      ttl_ms: task.ttl_ms,
      reason: task.reason,
      expected_output: task.expected_output,
      approval_required: task.approval_required,
      created_at: task.created_at,
      expires_at: task.expires_at,
    };
    const sent = this.transports.sendToDevice(task.device_id, { type: 'task.request', task: payload });
    if (sent) {
      task.delivery_attempts += 1;
      task.last_delivered_at = isoNow();
      this.store.schedulePersist();
    }
    return sent;
  }

  deliverPending(deviceId: string): void {
    const pending = Object.values(this.store.state.tasks)
      .filter((t) => t.device_id === deviceId && (t.status === 'QUEUED' || t.status === 'WAITING_FOR_APPROVAL'))
      .filter((t) => Date.parse(t.expires_at) > Date.now())
      .sort((a, b) => Date.parse(a.created_at) - Date.parse(b.created_at));
    for (const task of pending) {
      if (task.status === 'WAITING_FOR_APPROVAL' && task.approval) {
        task.approval.state = 'pending';
        task.approval.decided_at = null;
      }
      this.deliverTask(task);
    }
  }

  // ------------------------------------------------------------ device input

  private owned(deviceId: string, taskId: unknown): TaskRecord | undefined {
    if (typeof taskId !== 'string') return undefined;
    const task = this.store.state.tasks[taskId];
    if (!task || task.device_id !== deviceId) return undefined;
    return task;
  }

  applyDeviceStatus(deviceId: string, msg: Record<string, unknown>): void {
    const task = this.owned(deviceId, msg.task_id);
    if (!task || TERMINAL_STATUSES.has(task.status)) return;
    const status = msg.status as TaskStatus;
    const now = isoNow();
    if (status === 'RUNNING' && (task.status === 'QUEUED' || task.status === 'WAITING_FOR_APPROVAL')) {
      task.status = 'RUNNING';
      task.started_at = task.started_at ?? now;
      task.stage = asString(msg.stage, 120) ?? task.stage;
      task.updated_at = now;
      this.store.audit({
        event: 'task.started',
        actor: 'device',
        device_id: task.device_id,
        session_id: task.session_id,
        client_name: task.client_name,
        task_id: task.task_id,
        detail: { operation: task.operation },
      });
      this.transports.emitToSession(task.session_id, { type: 'task.status', task });
      this.store.persist();
    } else if (status === 'WAITING_FOR_APPROVAL' && task.status === 'QUEUED') {
      task.status = 'WAITING_FOR_APPROVAL';
      task.updated_at = now;
      this.transports.emitToSession(task.session_id, { type: 'task.status', task });
      this.store.persist();
    }
  }

  applyDeviceProgress(deviceId: string, msg: Record<string, unknown>): void {
    const task = this.owned(deviceId, msg.task_id);
    if (!task || TERMINAL_STATUSES.has(task.status)) return;
    let progress: number | null = null;
    if (typeof msg.progress === 'number' && Number.isFinite(msg.progress)) {
      progress = clamp(Math.round(msg.progress), 0, 100);
    }
    const message = asString(msg.message, 500);
    const stage = asString(msg.stage, 120);
    if (progress !== null) task.progress = progress;
    if (message !== null) task.progress_message = message;
    if (stage !== null) task.stage = stage;
    task.updated_at = isoNow();
    this.transports.emitToSession(task.session_id, {
      type: 'task.progress',
      task_id: task.task_id,
      status: task.status,
      progress: task.progress,
      message: task.progress_message,
      stage: task.stage,
    });
    this.store.schedulePersist();
  }

  applyApprovalRequest(deviceId: string, msg: Record<string, unknown>): void {
    const task = this.owned(deviceId, msg.task_id);
    if (!task || TERMINAL_STATUSES.has(task.status)) return;
    const raw = (msg.approval && typeof msg.approval === 'object' ? msg.approval : {}) as Record<string, unknown>;
    const now = isoNow();
    const approval: ApprovalInfo = {
      required: true,
      state: 'pending',
      permission_level: typeof raw.permission_level === 'number' ? raw.permission_level : 2,
      category: asString(raw.category, 64) ?? undefined,
      what: asString(raw.what, 2000) ?? undefined,
      why: asString(raw.why, 2000) ?? undefined,
      affected: Array.isArray(raw.affected) ? raw.affected.filter((x): x is string => typeof x === 'string').slice(0, 50).map((x) => x.slice(0, 500)) : [],
      consequences: asString(raw.consequences, 1000) ?? undefined,
      reversible: typeof raw.reversible === 'boolean' ? raw.reversible : undefined,
      requested_at: now,
      decided_at: null,
    };
    task.approval = approval;
    task.status = 'WAITING_FOR_APPROVAL';
    task.updated_at = now;
    this.store.audit({
      event: 'approval.requested',
      actor: 'device',
      device_id: task.device_id,
      session_id: task.session_id,
      client_name: task.client_name,
      task_id: task.task_id,
      detail: { category: approval.category, permission_level: approval.permission_level },
    });
    this.transports.emitToSession(task.session_id, { type: 'approval.requested', task_id: task.task_id, approval, task });
    this.transports.emitToSession(task.session_id, { type: 'task.status', task });
    this.store.persist();
  }

  applyApprovalResult(deviceId: string, msg: Record<string, unknown>): void {
    const task = this.owned(deviceId, msg.task_id);
    if (!task || TERMINAL_STATUSES.has(task.status)) return;
    if (!task.approval) {
      task.approval = { required: true, state: 'pending' };
    }
    const approved = msg.approved === true;
    const now = isoNow();
    task.approval.state = approved ? 'approved' : 'rejected';
    task.approval.decided_at = now;
    if (typeof msg.reason === 'string') task.approval.reason = msg.reason.slice(0, 500);
    task.updated_at = now;
    this.store.audit({
      event: 'approval.completed',
      actor: 'device',
      device_id: task.device_id,
      session_id: task.session_id,
      client_name: task.client_name,
      task_id: task.task_id,
      detail: { approved },
    });
    this.transports.emitToSession(task.session_id, { type: 'approval.completed', task_id: task.task_id, approved, approval: task.approval, task });
    if (!approved && (task.status === 'WAITING_FOR_APPROVAL' || task.status === 'QUEUED')) {
      this.finalize(task, 'FAILED', {
        error: { code: 'APPROVAL_REJECTED', message: 'The local user rejected the approval request on the device.' },
        event: 'task.failed',
      });
    } else {
      this.store.persist();
    }
  }

  applyDeviceResult(deviceId: string, msg: Record<string, unknown>): { accepted: boolean; reason?: string } {
    const taskId = typeof msg.task_id === 'string' ? msg.task_id : '';
    const task = this.store.state.tasks[taskId];
    if (!task) return { accepted: false, reason: 'TASK_NOT_FOUND' };
    if (task.device_id !== deviceId) return { accepted: false, reason: 'DEVICE_MISMATCH' };
    if (TERMINAL_STATUSES.has(task.status)) return { accepted: false, reason: 'TASK_ALREADY_TERMINAL' };

    const now = isoNow();
    const ok = msg.ok === true;
    const startedAt = task.started_at ?? (typeof msg.started_at === 'string' ? msg.started_at : now);
    const completedAt = typeof msg.completed_at === 'string' ? msg.completed_at : now;
    const duration = typeof msg.duration_ms === 'number' && Number.isFinite(msg.duration_ms)
      ? Math.max(0, Math.round(msg.duration_ms))
      : Math.max(0, Date.parse(completedAt) - Date.parse(startedAt));

    task.started_at = startedAt;
    task.updated_at = completedAt;

    if (ok) {
      task.result = { ok: true, output: msg.output === undefined ? null : msg.output, error: null, duration_ms: duration, started_at: startedAt, completed_at: completedAt };
      task.error = null;
      this.finalize(task, 'COMPLETED', { event: 'task.completed', completedAt });
    } else {
      const error = normalizeTaskError(msg.error);
      task.error = error;
      task.result = { ok: false, output: msg.output === undefined ? null : msg.output, error, duration_ms: duration, started_at: startedAt, completed_at: completedAt };
      if (error.code === 'CANCELLED') {
        this.finalize(task, 'CANCELLED', { event: 'task.cancelled', completedAt });
      } else {
        this.finalize(task, 'FAILED', { event: 'task.failed', completedAt });
      }
    }
    return { accepted: true };
  }

  // ---------------------------------------------------------------- cancel

  cancelTask(session: SessionRecord, taskId: string): { task: TaskRecord; already_terminal: boolean } {
    const task = this.store.state.tasks[taskId];
    if (!task || task.session_id !== session.session_id) {
      throw new ApiError(404, ErrorCodes.TASK_NOT_FOUND, `Task '${taskId}' was not found in this session.`);
    }
    if (TERMINAL_STATUSES.has(task.status)) return { task, already_terminal: true };

    const now = isoNow();
    if (task.status === 'QUEUED' || task.status === 'WAITING_FOR_APPROVAL') {
      this.finalize(task, 'CANCELLED', {
        event: 'task.cancelled',
        error: { code: 'CANCELLED', message: 'Task cancelled before execution.' },
      });
      this.transports.sendToDevice(task.device_id, { type: 'task.cancel', task_id: task.task_id, reason: 'cancelled_by_client' });
      return { task, already_terminal: false };
    }

    // RUNNING
    task.cancel_requested_at = task.cancel_requested_at ?? now;
    if (!this.transports.isDeviceOnline(task.device_id)) {
      this.finalize(task, 'CANCELLED', {
        event: 'task.cancelled',
        error: { code: 'CANCELLED', message: 'Task cancelled while the device was offline.' },
      });
      return { task, already_terminal: false };
    }
    task.cancel_requested_at = task.cancel_requested_at ?? now;
    task.updated_at = now;
    this.transports.sendToDevice(task.device_id, { type: 'task.cancel', task_id: task.task_id, reason: 'cancelled_by_client' });
    this.store.audit({
      event: 'task.cancel_requested',
      actor: 'session',
      device_id: task.device_id,
      session_id: task.session_id,
      client_name: task.client_name,
      task_id: task.task_id,
    });
    this.store.persist();
    return { task, already_terminal: false };
  }

  private finalize(
    task: TaskRecord,
    status: TaskStatus,
    opts: { error?: TaskError; event: string; completedAt?: string },
  ): void {
    const now = opts.completedAt ?? isoNow();
    task.status = status;
    task.completed_at = now;
    task.updated_at = now;
    if (opts.error) task.error = opts.error;
    const startedAt = task.started_at;
    // Prefer the device-reported duration when the device supplied one.
    const deviceDuration = task.result?.duration_ms;
    const duration = typeof deviceDuration === 'number' && opts.completedAt && task.result?.completed_at === opts.completedAt
      ? deviceDuration
      : startedAt
        ? Math.max(0, Date.parse(now) - Date.parse(startedAt))
        : 0;
    const output = task.result?.output ?? null;
    task.result = {
      ok: status === 'COMPLETED',
      output,
      error: task.error,
      duration_ms: duration,
      started_at: startedAt,
      completed_at: now,
    };
    this.store.audit({
      event: opts.event,
      actor: 'relay',
      device_id: task.device_id,
      session_id: task.session_id,
      client_name: task.client_name,
      task_id: task.task_id,
      detail: { operation: task.operation, status, error_code: task.error?.code ?? null },
    });
    this.transports.emitToSession(task.session_id, { type: opts.event, task });
    this.store.persist();
  }

  // ---------------------------------------------------------------- sweeper

  /** Expire stale tasks / claims and prune old records. Returns true when state changed. */
  sweep(): boolean {
    const state = this.store.state;
    const nowMs = Date.now();
    let changed = false;

    for (const task of Object.values(state.tasks)) {
      if (TERMINAL_STATUSES.has(task.status)) continue;

      if (task.status === 'QUEUED' || task.status === 'WAITING_FOR_APPROVAL') {
        if (nowMs > Date.parse(task.expires_at)) {
          this.finalize(task, 'EXPIRED', {
            event: 'task.failed',
            error: { code: 'TASK_EXPIRED', message: 'Task expired before it could be executed.' },
          });
          if (task.approval && task.approval.state === 'pending') task.approval.state = 'rejected';
          this.transports.sendToDevice(task.device_id, { type: 'task.cancel', task_id: task.task_id, reason: 'task_expired' });
          changed = true;
        }
        continue;
      }

      if (task.status === 'RUNNING') {
        if (task.cancel_requested_at && nowMs - Date.parse(task.cancel_requested_at) > this.config.cancelAckGraceMs) {
          this.finalize(task, 'CANCELLED', {
            event: 'task.cancelled',
            error: { code: 'CANCELLED', message: 'Task cancelled by request; the device did not confirm in time.' },
          });
          changed = true;
          continue;
        }
        const startedMs = task.started_at ? Date.parse(task.started_at) : Date.parse(task.created_at);
        if (nowMs - startedMs > task.timeout_ms + this.config.streamingGraceMs) {
          this.finalize(task, 'FAILED', {
            event: 'task.failed',
            error: { code: 'DEVICE_TIMEOUT', message: 'The device did not report a result before the execution deadline.' },
          });
          this.transports.sendToDevice(task.device_id, { type: 'task.cancel', task_id: task.task_id, reason: 'device_timeout' });
          changed = true;
        }
      }
    }

    // Pending claims that were never approved/rejected expire.
    for (const claim of Object.values(state.claims)) {
      if (claim.status === 'pending_approval' && nowMs > Date.parse(claim.expires_at)) {
        claim.status = 'expired';
        claim.resolved_at = new Date(nowMs).toISOString();
        this.transports.sendToDevice(claim.device_id, { type: 'pairing.expired', claim_id: claim.claim_id });
        changed = true;
      }
    }

    // Prune old pairings / claims.
    const retainMs = 60 * 60 * 1000;
    for (const [id, pairing] of Object.entries(state.pairings)) {
      if (nowMs - Date.parse(pairing.expires_at) > retainMs) {
        delete state.pairings[id];
        changed = true;
      }
    }
    for (const [id, claim] of Object.entries(state.claims)) {
      const ref = claim.resolved_at ?? claim.expires_at;
      if (nowMs - Date.parse(ref) > retainMs) {
        delete state.claims[id];
        changed = true;
      }
    }
    // Prune old sessions (keep revoked/expired for 24h for audit correlation).
    for (const [id, session] of Object.entries(state.sessions)) {
      const ref = session.revoked_at ?? session.expires_at;
      if (nowMs - Date.parse(ref) > 24 * 60 * 60 * 1000) {
        delete state.sessions[id];
        changed = true;
      }
    }
    // Prune terminal tasks older than 24h and cap total tasks.
    const terminalIds = Object.values(state.tasks)
      .filter((t) => TERMINAL_STATUSES.has(t.status) && nowMs - Date.parse(t.completed_at ?? t.updated_at) > 24 * 60 * 60 * 1000)
      .map((t) => t.task_id);
    for (const id of terminalIds) {
      delete state.tasks[id];
      changed = true;
    }
    const all = Object.values(state.tasks);
    if (all.length > 5000) {
      all.sort((a, b) => Date.parse(a.created_at) - Date.parse(b.created_at));
      for (const t of all.slice(0, all.length - 5000)) {
        if (TERMINAL_STATUSES.has(t.status)) {
          delete state.tasks[t.task_id];
          changed = true;
        }
      }
    }
    if (changed) this.store.persist();
    return changed;
  }
}
