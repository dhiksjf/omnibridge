// Shared server-side data model. Every object here is persisted in the relay
// state file and/or returned by the public HTTP API.

export type TaskStatus =
  | 'QUEUED'
  | 'WAITING_FOR_APPROVAL'
  | 'RUNNING'
  | 'COMPLETED'
  | 'FAILED'
  | 'CANCELLED'
  | 'EXPIRED';

export const TERMINAL_STATUSES: ReadonlySet<TaskStatus> = new Set<TaskStatus>([
  'COMPLETED',
  'FAILED',
  'CANCELLED',
  'EXPIRED',
]);

export interface ToolDefinition {
  name: string;
  title?: string;
  description?: string;
  category?: string;
  level?: number;
  [key: string]: unknown;
}

export interface PermissionSetting {
  enabled: boolean;
  level: number;
}

export interface DeviceRecord {
  device_id: string;
  name: string;
  os: string;
  agent_version: string;
  /** SHA-256 of the device's locally generated enrollment key (never the key itself). */
  enrollment_hash: string;
  /** SHA-256 of the relay-issued device token. */
  device_token_hash: string;
  registered_at: string;
  last_seen_at: string | null;
  connected_since: string | null;
  workspace: { name: string } | null;
  permissions: Record<string, PermissionSetting> | null;
  tools: ToolDefinition[];
  tools_reported_at: string | null;
}

export interface SessionRecord {
  session_id: string;
  device_id: string;
  client_name: string;
  token_hash: string;
  created_at: string;
  expires_at: string;
  revoked_at: string | null;
  last_used_at: string | null;
}

export interface PairingCodeRecord {
  pairing_id: string;
  device_id: string;
  code_hash: string;
  created_at: string;
  expires_at: string;
  used: boolean;
  claim_id: string | null;
}

export interface PairingClaimRecord {
  claim_id: string;
  claim_secret_hash: string;
  pairing_id: string;
  device_id: string;
  client_name: string;
  status: 'pending_approval' | 'approved' | 'rejected' | 'expired';
  created_at: string;
  expires_at: string;
  resolved_at: string | null;
  session_id: string | null;
  /** Plaintext access token held only until the claim is polled once after approval. */
  access_token: string | null;
  delivered_at: string | null;
}

export interface ApprovalInfo {
  required: boolean;
  state: 'pending' | 'approved' | 'rejected';
  permission_level?: number;
  category?: string;
  what?: string;
  why?: string;
  affected?: string[];
  consequences?: string;
  reversible?: boolean;
  requested_at?: string;
  decided_at?: string | null;
  reason?: string;
}

export interface TaskError {
  code: string;
  message: string;
  details?: unknown;
}

export interface TaskResult {
  ok: boolean;
  output: unknown;
  error?: TaskError | null;
  duration_ms?: number;
  started_at?: string | null;
  completed_at?: string | null;
}

export interface TaskRecord {
  task_id: string;
  device_id: string;
  session_id: string;
  client_name: string;
  operation: string;
  arguments: Record<string, unknown>;
  workspace: string | null;
  timeout_ms: number;
  ttl_ms: number;
  reason: string | null;
  expected_output: string | null;
  approval_required: boolean;
  status: TaskStatus;
  progress: number | null;
  progress_message: string | null;
  stage: string | null;
  approval: ApprovalInfo | null;
  result: TaskResult | null;
  error: TaskError | null;
  created_at: string;
  updated_at: string;
  started_at: string | null;
  completed_at: string | null;
  expires_at: string;
  cancel_requested_at: string | null;
  delivery_attempts: number;
  last_delivered_at: string | null;
}

export interface AuditRecord {
  audit_id: string;
  ts: string;
  event: string;
  actor: 'anonymous' | 'device' | 'session' | 'relay';
  device_id?: string | null;
  session_id?: string | null;
  client_name?: string | null;
  task_id?: string | null;
  ip?: string | null;
  detail?: Record<string, unknown> | null;
}

export interface RelayState {
  version: 1;
  devices: Record<string, DeviceRecord>;
  sessions: Record<string, SessionRecord>;
  pairings: Record<string, PairingCodeRecord>;
  claims: Record<string, PairingClaimRecord>;
  tasks: Record<string, TaskRecord>;
  audit: AuditRecord[];
}
