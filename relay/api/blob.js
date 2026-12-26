import { put, get, list, del } from '@vercel/blob';
import { authorized, safePath, deny, bad } from './_auth.js';

// GET    /api/blob?p=dev/file/part   -> encrypted bytes
// PUT    /api/blob?p=dev/file/part   -> store encrypted bytes (<= 4 MB per request)
// DELETE /api/blob?p=dev/file/       -> delete everything under that prefix (receiver confirms it saved the file)
// DELETE /api/blob?p=dev/flag        -> delete just that one (no trailing slash = exact path)
export async function GET(request) {
  if (!authorized(request)) return deny();
  const p = safePath(new URL(request.url).searchParams.get('p'));
  if (!p) return bad();
  const r = await get('q/' + p, { access: 'private', useCache: false });
  if (!r || r.statusCode !== 200) return new Response('not found', { status: 404 });
  return new Response(r.stream, { headers: { 'content-type': 'application/octet-stream', 'cache-control': 'no-store' } });
}

export async function PUT(request) {
  if (!authorized(request)) return deny();
  const p = safePath(new URL(request.url).searchParams.get('p'));
  if (!p) return bad();
  const body = Buffer.from(await request.arrayBuffer());
  if (body.length > 4.4 * 1024 * 1024) return new Response('too large', { status: 413 });
  await put('q/' + p, body, {
    access: 'private', addRandomSuffix: false, allowOverwrite: true,
    contentType: 'application/octet-stream', cacheControlMaxAge: 60,
  });
  return new Response('ok');
}

export async function DELETE(request) {
  if (!authorized(request)) return deny();
  const p = safePath(new URL(request.url).searchParams.get('p'));
  if (!p) return bad();
  let cursor, n = 0;
  do {
    const r = await list({ prefix: 'q/' + p, cursor, limit: 1000 });
    const hit = p.endsWith('/') ? r.blobs : r.blobs.filter(b => b.pathname === 'q/' + p);
    if (hit.length) { await del(hit.map(b => b.url)); n += hit.length; }
    cursor = r.hasMore ? r.cursor : undefined;
  } while (cursor);
  return new Response(String(n));
}
