import { createHash, randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';

/** Cryptographically secure random token, base64url (default 256 bits). */
export function randomToken(bytes = 32): string {
  return randomBytes(bytes).toString('base64url');
}

export function sha256Hex(value: string): string {
  return createHash('sha256').update(value, 'utf8').digest('hex');
}

/** Constant-time string comparison for hex digests / tokens. */
export function safeEqual(a: string, b: string): boolean {
  const ab = Buffer.from(a, 'utf8');
  const bb = Buffer.from(b, 'utf8');
  if (ab.length !== bb.length) return false;
  return timingSafeEqual(ab, bb);
}

export function uuid(): string {
  return randomUUID();
}

// 32 unambiguous symbols (no I, O, 0, 1). 8 characters => 40 bits of entropy.
const PAIRING_ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';

export function generatePairingCode(): string {
  const bytes = randomBytes(8);
  let out = '';
  for (let i = 0; i < 8; i += 1) {
    out += PAIRING_ALPHABET[bytes[i]! % PAIRING_ALPHABET.length];
    if (i === 3) out += '-';
  }
  return out;
}

export function normalizePairingCode(input: string): string {
  const raw = input.toUpperCase().replace(/[^A-Z0-9]/g, '');
  if (raw.length !== 8) return raw;
  return `${raw.slice(0, 4)}-${raw.slice(4)}`;
}

const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export function isUuidLike(value: unknown): value is string {
  return typeof value === 'string' && UUID_RE.test(value);
}

const HEX64_RE = /^[0-9a-f]{64}$/i;
export function isHex64(value: unknown): value is string {
  return typeof value === 'string' && HEX64_RE.test(value);
}
