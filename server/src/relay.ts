import type { RelayConfig } from './config.js';
import { RelayStore } from './store.js';
import { TaskManager } from './tasks/manager.js';
import { Hub } from './websocket/hub.js';
import { RateLimiter } from './util/rate-limit.js';

/** Wires together the persistent store, task manager, rate limiter and WebSocket hub. */
export class Relay {
  readonly store: RelayStore;
  readonly limiter = new RateLimiter();
  readonly tasks: TaskManager;
  readonly hub: Hub;
  private sweeper: NodeJS.Timeout | null = null;

  constructor(readonly config: RelayConfig) {
    this.store = new RelayStore(config.dataFile);
    this.tasks = new TaskManager(this.store, config, {
      sendToDevice: (deviceId, message) => this.hub.sendToDevice(deviceId, message),
      emitToSession: (sessionId, event) => this.hub.emitToSession(sessionId, event),
      emitToDeviceSessions: (deviceId, event) => this.hub.emitToDeviceSessions(deviceId, event),
      isDeviceOnline: (deviceId) => this.hub.isOnline(deviceId),
    });
    this.hub = new Hub(this);
  }

  start(): void {
    if (this.sweeper) return;
    this.sweeper = setInterval(() => {
      try {
        this.tasks.sweep();
      } catch (err) {
        console.error(JSON.stringify({ level: 'error', event: 'sweeper_failed', error: String(err) }));
      }
    }, 1000);
    this.sweeper.unref?.();
  }

  stop(): void {
    if (this.sweeper) {
      clearInterval(this.sweeper);
      this.sweeper = null;
    }
    this.hub.close();
    this.store.flush();
  }
}
