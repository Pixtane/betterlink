import { timingSafeEqual } from 'node:crypto';

// Every request must carry the relay key (env RELAY_KEY) — set per deployment, never in the app source.
export function authorized(request) {
  return same(request.headers.get('x-relay-key'), process.env.RELAY_KEY);
}

// False when the secret isn't set (or too short to be one), so a missing setting never opens anything.
// Compares byte lengths: timingSafeEqual throws when they differ, and characters can be longer than one byte.
export function same(got, want, min = 32) {
  const a = Buffer.from(got || ''), b = Buffer.from(want || '');
  return b.length >= min && a.length === b.length && timingSafeEqual(a, b);
}

// Paths are opaque ids made by the apps: <deviceId>/<fileId>/<part> — no file names ever reach the relay.
export function safePath(p) {
  return typeof p === 'string' && /^[A-Za-z0-9_-]{6,64}(\/[A-Za-z0-9_.-]{1,80}){0,2}\/?$/.test(p) ? p : null;
}

export const deny = () => new Response('forbidden', { status: 403 });
export const bad = () => new Response('bad request', { status: 400 });
