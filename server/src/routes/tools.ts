import type { FastifyInstance } from 'fastify';
import { catalog, toolByName } from '../catalog.js';
import { ApiError, ErrorCodes } from '../errors.js';
import { requireSession } from '../http/auth.js';
import { enforceLimit } from '../http/views.js';
import type { Relay } from '../relay.js';

export function registerToolRoutes(app: FastifyInstance, relay: Relay): void {
  app.get('/v1/tools', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    requireSession(relay, req);
    return {
      protocol_version: catalog.protocol_version,
      description: catalog.description,
      permission_levels: catalog.permission_levels,
      permission_categories: catalog.permission_categories,
      tools: catalog.tools,
    };
  });

  app.get<{ Params: { name: string } }>('/v1/tools/:name', async (req) => {
    enforceLimit(relay, req, 'session', relay.config.limits.sessionPerMinute, 60_000);
    requireSession(relay, req);
    const tool = toolByName.get(req.params.name);
    if (!tool) {
      throw new ApiError(404, ErrorCodes.UNKNOWN_OPERATION, `Operation '${req.params.name}' is not part of the OmniBridge tool catalog.`);
    }
    return { protocol_version: catalog.protocol_version, tool };
  });
}
