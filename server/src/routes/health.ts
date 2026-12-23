import type { FastifyInstance } from 'fastify';
import { catalog } from '../catalog.js';
import type { Relay } from '../relay.js';

export function registerHealthRoutes(app: FastifyInstance, relay: Relay): void {
  app.get('/health', async () => ({
    status: 'ok',
    service: 'omnibridge-relay',
    version: relay.config.version,
    protocol_version: catalog.protocol_version,
    time: new Date().toISOString(),
    uptime_s: Math.round(process.uptime()),
    devices_registered: Object.keys(relay.store.state.devices).length,
    devices_online: relay.hub.onlineDeviceIds().length,
    tasks_total: Object.keys(relay.store.state.tasks).length,
  }));

  app.get('/', async () => ({
    service: 'omnibridge-relay',
    version: relay.config.version,
    protocol_version: catalog.protocol_version,
    health: '/health',
    api_base: '/v1',
    websocket: { device: '/ws/device', ai: '/ws/ai' },
    documentation: 'https://github.com/dhiksjf/omnibridge/blob/main/docs/API.md',
  }));
}
