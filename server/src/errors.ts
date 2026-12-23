// Typed API error. Every route throws ApiError (or lets Fastify validation
// errors bubble) and the central error handler renders the JSON envelope:
//   { "error": { "code", "message", "details"? }, "request_id" }

export class ApiError extends Error {
  readonly statusCode: number;
  readonly code: string;
  readonly details?: unknown;

  constructor(statusCode: number, code: string, message: string, details?: unknown) {
    super(message);
    this.name = 'ApiError';
    this.statusCode = statusCode;
    this.code = code;
    this.details = details;
  }
}

export const ErrorCodes = {
  INVALID_REQUEST: 'INVALID_REQUEST',
  INVALID_JSON: 'INVALID_JSON',
  NOT_FOUND: 'NOT_FOUND',
  RATE_LIMITED: 'RATE_LIMITED',
  UNAUTHENTICATED: 'UNAUTHENTICATED',
  INVALID_TOKEN: 'INVALID_TOKEN',
  SESSION_EXPIRED: 'SESSION_EXPIRED',
  SESSION_REVOKED: 'SESSION_REVOKED',
  DEVICE_CREDENTIAL_REVOKED: 'DEVICE_CREDENTIAL_REVOKED',
  FORBIDDEN_DEVICE: 'FORBIDDEN_DEVICE',
  DEVICE_NOT_FOUND: 'DEVICE_NOT_FOUND',
  DEVICE_ID_CONFLICT: 'DEVICE_ID_CONFLICT',
  DEVICE_OFFLINE: 'DEVICE_OFFLINE',
  PAIRING_CODE_INVALID: 'PAIRING_CODE_INVALID',
  PAIRING_CODE_USED: 'PAIRING_CODE_USED',
  PAIRING_CODE_EXPIRED: 'PAIRING_CODE_EXPIRED',
  CLAIM_NOT_FOUND: 'CLAIM_NOT_FOUND',
  CLAIM_SECRET_INVALID: 'CLAIM_SECRET_INVALID',
  UNKNOWN_OPERATION: 'UNKNOWN_OPERATION',
  TASK_NOT_FOUND: 'TASK_NOT_FOUND',
  TASK_ID_CONFLICT: 'TASK_ID_CONFLICT',
  INTERNAL_ERROR: 'INTERNAL_ERROR',
} as const;
