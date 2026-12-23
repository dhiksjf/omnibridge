// Small in-memory sliding-window rate limiter. Single-instance relay only;
// sufficient for the Koyeb free/hobby single-replica deployment model.

export interface RateLimitResult {
  allowed: boolean;
  retryAfterSeconds: number;
  remaining: number;
}

export class RateLimiter {
  private readonly buckets = new Map<string, number[]>();
  private readonly now: () => number;

  constructor(now: () => number = Date.now) {
    this.now = now;
  }

  check(key: string, limit: number, windowMs: number): RateLimitResult {
    const t = this.now();
    const existing = this.buckets.get(key) ?? [];
    const hits = existing.filter((ts) => t - ts < windowMs);
    if (hits.length >= limit) {
      this.buckets.set(key, hits);
      const retryAfterSeconds = Math.max(1, Math.ceil((hits[0]! + windowMs - t) / 1000));
      return { allowed: false, retryAfterSeconds, remaining: 0 };
    }
    hits.push(t);
    this.buckets.set(key, hits);
    if (this.buckets.size > 5000) this.prune(t);
    return { allowed: true, retryAfterSeconds: 0, remaining: limit - hits.length };
  }

  reset(): void {
    this.buckets.clear();
  }

  private prune(t: number): void {
    const maxWindow = 2 * 60 * 60 * 1000;
    for (const [key, hits] of this.buckets) {
      const fresh = hits.filter((ts) => t - ts < maxWindow);
      if (fresh.length === 0) this.buckets.delete(key);
      else this.buckets.set(key, fresh);
    }
  }
}
