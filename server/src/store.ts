import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';
import type { AuditRecord, RelayState } from './types.js';
import { uuid } from './util/crypto.js';

function emptyState(): RelayState {
  return { version: 1, devices: {}, sessions: {}, pairings: {}, claims: {}, tasks: {}, audit: [] };
}

/**
 * JSON-file backed state store with atomic writes (write temp file, rename).
 * A single relay instance owns the file. Pass null for pure in-memory storage
 * (used by tests).
 */
export class RelayStore {
  state: RelayState = emptyState();
  private readonly file: string | null;
  private persistTimer: NodeJS.Timeout | null = null;

  constructor(file: string | null) {
    this.file = file;
    if (file) this.load();
  }

  private load(): void {
    if (!this.file || !existsSync(this.file)) return;
    try {
      const parsed = JSON.parse(readFileSync(this.file, 'utf8')) as Partial<RelayState>;
      const base = emptyState();
      this.state = {
        version: 1,
        devices: parsed.devices && typeof parsed.devices === 'object' ? parsed.devices : base.devices,
        sessions: parsed.sessions && typeof parsed.sessions === 'object' ? parsed.sessions : base.sessions,
        pairings: parsed.pairings && typeof parsed.pairings === 'object' ? parsed.pairings : base.pairings,
        claims: parsed.claims && typeof parsed.claims === 'object' ? parsed.claims : base.claims,
        tasks: parsed.tasks && typeof parsed.tasks === 'object' ? parsed.tasks : base.tasks,
        audit: Array.isArray(parsed.audit) ? parsed.audit : [],
      };
    } catch (err) {
      const backup = `${this.file}.corrupt-${Date.now()}`;
      try {
        renameSync(this.file, backup);
      } catch {
        // ignore
      }
      console.error(JSON.stringify({ level: 'error', msg: 'state file unreadable; starting fresh', backup, error: String(err) }));
      this.state = emptyState();
    }
  }

  /** Synchronous atomic persistence. */
  persist(): void {
    if (!this.file) return;
    try {
      mkdirSync(dirname(this.file), { recursive: true });
      const tmp = `${this.file}.${process.pid}.tmp`;
      writeFileSync(tmp, JSON.stringify(this.state), 'utf8');
      renameSync(tmp, this.file);
    } catch (err) {
      console.error(JSON.stringify({ level: 'error', msg: 'failed to persist state', error: String(err) }));
    }
  }

  /** Debounced persistence for high-frequency, low-importance updates (progress). */
  schedulePersist(): void {
    if (!this.file || this.persistTimer) return;
    this.persistTimer = setTimeout(() => {
      this.persistTimer = null;
      this.persist();
    }, 50);
    this.persistTimer.unref?.();
  }

  flush(): void {
    if (this.persistTimer) {
      clearTimeout(this.persistTimer);
      this.persistTimer = null;
    }
    this.persist();
  }

  audit(entry: Omit<AuditRecord, 'audit_id' | 'ts'> & { ts?: string }): AuditRecord {
    const record: AuditRecord = {
      ...entry,
      audit_id: uuid(),
      ts: entry.ts ?? new Date().toISOString(),
    };
    this.state.audit.push(record);
    if (this.state.audit.length > 5000) this.state.audit.splice(0, this.state.audit.length - 5000);
    this.schedulePersist();
    return record;
  }
}
