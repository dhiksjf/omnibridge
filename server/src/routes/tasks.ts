import type { FastifyInstance } from 'fastify';
import { ApiError, ErrorCodes } from '../errors.js';
import { requireSession } from '../http/auth.js';
import { enforceLimit, taskFinished } from '../http/views.js';
import type { Relay } from '../relay.js';
import type { CreateTaskInput } from '../tasks/manager.js';
import type { SessionRecord, TaskRecord } from '../types.js';

const createTaskSchema = {
  type: 'object',
  required: ['device_id', 'operation'],
  additionalProperties: false,
  properties: {
    task_id: { type: 'string', pattern: '^[A-Za-z0-9._:-]{1,128}$' },
    device_id: { type: 'string', minLength: 1, maxLength: 128 },
    operation: { type: 'string', minLength: 1, maxLength: 80 },
    arguments: { type: 'object' },
    workspace: { type: ['string', 'null'], maxLength: 260 },
    timeout_ms: { type: 'integer', minimum: 1000, maximum: 1800000 },
    ttl_ms: { type: 'integer', minimum: 5000, maximum: 3600000 },
    expected_output: { type: ['string', 'null'], maxLength: 2000 },
    reason: { type: ['string', 'null'], maxLength: 2000 },
    approval_required: { type: 'boolean' },
  },
} as const;

const listTasksSchema = {
  type: 'object',
  additionalProperties: false,
  properties: {
    status: {
      type: 'string',
      enum: ['QUEUED', 'WAITING_FOR_APPROVAL', 'RUNNING', 'COMPLETED', 'FAILED', 'CANCELLED', 'EXPIRED'],
    },
    limit: { type: 'integer', minimum: 1, maximum: 200, default: 50 },
    offset: { type: 'integer', minimum: 0, maximum: 100000, default: 0 },
  },
} as const;

function scopedTask(relay: Relay, session: SessionRecord, taskId: string): TaskRecord {
  const task = relay.tasks.getTask(taskId);
  if (!task || task.session_id !== session.session_id) {
    throw new ApiError(404, ErrorCodes.TASK_NOT_FOUND, `Task '${taskId}' was not found in this session.`);
  }
  return task;
}

export function registerTaskRoutes(app: FastifyInstance, relay: Relay): void {
  app.post('/v1/tasks', { schema: { body: createTaskSchema } }, async (req, reply) => {
    const session = requireSession(relay, req);
    const tokenKey = `task:${session.session_id}`;
    const result = relay.limiter.check(tokenKey, 240, 60_000);
    if (!result.allowed) {
      throw new ApiError(429, ErrorCodes.RATE_LIMITED, `Rate limit exceeded for task submission. Retry after ${result.retryAfterSeconds} seconds.`, {
        retry_after_seconds: result.retryAfterSeconds,
      });
    }
    const body = req.body as CreateTaskInput;
    const { task, created } = relay.tasks.createTask(session, body);
    reply.header('location', `/v1/tasks/${task.task_id}`);
    return reply.code(created ? 202 : 200).send({ task, deduplicated: !created });
  });

  app.get('/v1/tasks', { schema: { querystring: listTasksSchema } }, async (req) => {
    const session = requireSession(relay, req);
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const q = req.query as { status?: string; limit: number; offset: number };
    const { tasks, total } = relay.tasks.listTasks(session, { status: q.status, limit: q.limit, offset: q.offset });
    return { tasks, total, limit: q.limit, offset: q.offset };
  });

  app.get<{ Params: { task_id: string } }>('/v1/tasks/:task_id', async (req) => {
    const session = requireSession(relay, req);
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    return { task: scopedTask(relay, session, req.params.task_id) };
  });

  app.get<{ Params: { task_id: string } }>('/v1/tasks/:task_id/result', async (req, reply) => {
    const session = requireSession(relay, req);
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    const task = scopedTask(relay, session, req.params.task_id);
    if (!taskFinished(task)) {
      return reply.code(202).send({
        task_id: task.task_id,
        status: task.status,
        done: false,
        progress: task.progress,
        progress_message: task.progress_message,
        approval: task.approval,
        retry_after_ms: 1000,
      });
    }
    return reply.code(200).send({
      task_id: task.task_id,
      status: task.status,
      done: true,
      ok: task.status === 'COMPLETED',
      output: task.result?.output ?? null,
      error: task.error,
      approval: task.approval,
      result: task.result,
      started_at: task.started_at,
      completed_at: task.completed_at,
      duration_ms: task.result?.duration_ms ?? null,
      operation: task.operation,
      cancel_requested: task.cancel_requested_at !== null,
    });
  });

  app.post<{ Params: { task_id: string } }>('/v1/tasks/:task_id/cancel', async (req) => {
    const session = requireSession(relay, req);
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    return relay.tasks.cancelTask(session, req.params.task_id);
  });
}
