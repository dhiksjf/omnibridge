#!/usr/bin/env node
// Keeps generated copies of the canonical shared protocol artifacts in sync.
// Usage: node scripts/sync-shared.mjs
import { copyFileSync, mkdirSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const copies = [
  ['shared/protocol/tools.json', 'server/src/generated/tools.json', true],
  ['docs/AI_INSTRUCTIONS.md', 'AI_INSTRUCTIONS.md', false],
];

for (const [from, to, required] of copies) {
  const src = join(root, from);
  const dst = join(root, to);
  if (!existsSync(src)) {
    if (required) {
      console.error(`[sync-shared] missing source: ${from}`);
      process.exitCode = 1;
    } else {
      console.warn(`[sync-shared] optional source not present, skipped: ${from}`);
    }
    continue;
  }
  mkdirSync(dirname(dst), { recursive: true });
  const a = existsSync(dst) ? readFileSync(dst) : null;
  const b = readFileSync(src);
  if (a && a.equals(b)) {
    console.log(`[sync-shared] up to date: ${to}`);
  } else {
    copyFileSync(src, dst);
    console.log(`[sync-shared] synced: ${from} -> ${to}`);
  }
}
