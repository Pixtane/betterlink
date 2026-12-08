import { list } from '@vercel/blob';
import { authorized, deny } from './_auth.js';

// GET /api/stats -> "storedBytes<TAB>blobCount<TAB>storageLimit<TAB>advancedOpsLimit<TAB>simpleOpsLimit<TAB>transferLimit"
// The apps call this at most once a day, and only after they actually moved files through the relay.
// Limits are the plan's monthly allowances; override with env vars if your plan differs (defaults = Vercel Hobby).
export async function GET(request) {
  if (!authorized(request)) return deny();
  let cursor, bytes = 0, count = 0;
  do {
    const r = await list({ prefix: 'q/', cursor, limit: 1000 });
    for (const b of r.blobs) { bytes += b.size; count++; }
    cursor = r.hasMore ? r.cursor : undefined;
  } while (cursor);
  const env = (k, d) => Number(process.env[k]) > 0 ? Number(process.env[k]) : d;
  const line = [bytes, count,
    env('LIMIT_STORAGE_BYTES', 1e9), env('LIMIT_ADVANCED_OPS', 2000),
    env('LIMIT_SIMPLE_OPS', 10000), env('LIMIT_TRANSFER_BYTES', 10e9)].join('\t');
  return new Response(line, { headers: { 'content-type': 'text/plain', 'cache-control': 'no-store' } });
}
