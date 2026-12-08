import { timingSafeEqual } from 'node:crypto';

// Every request must carry the relay key (env RELAY_KEY) — set per deployment, never in the app source.
export function authorized(request) {
  const want = process.env.RELAY_KEY || '';
  const got = request.headers.get('x-relay-key') || '';
  if (want.length < 32 || got.length !== want.length) return false;
  return timingSafeEqual(Buffer.from(got), Buffer.from(want));
}

// Paths are opaque ids made by the apps: <deviceId>/<fileId>/<part> — no file names ever reach the relay.
export function safePath(p) {
  return typeof p === 'string' && /^[A-Za-z0-9_-]{6,64}(\/[A-Za-z0-9_.-]{1,80}){0,2}\/?$/.test(p) ? p : null;
}

export const deny = () => new Response('forbidden', { status: 403 });
export const bad = () => new Response('bad request', { status: 400 });
