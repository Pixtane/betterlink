import { list } from '@vercel/blob';
import { authorized, safePath, deny, bad } from './_auth.js';

// GET /api/list?p=dev/  -> lines "path<TAB>size<TAB>uploadedMs"
export async function GET(request) {
  if (!authorized(request)) return deny();
  const p = safePath(new URL(request.url).searchParams.get('p'));
  if (!p) return bad();
  const out = [];
  let cursor;
  do {
    const r = await list({ prefix: 'q/' + p, cursor, limit: 1000 });
    for (const b of r.blobs) out.push(`${b.pathname.slice(2)}\t${b.size}\t${new Date(b.uploadedAt).getTime()}`);
    cursor = r.hasMore ? r.cursor : undefined;
  } while (cursor);
  return new Response(out.join('\n'), { headers: { 'content-type': 'text/plain', 'cache-control': 'no-store' } });
}
