import { list, del } from '@vercel/blob';
import { same } from './_auth.js';

// Daily cron: removes encrypted data older than 24 h and tiny "done" receipts older than 7 days.
export async function GET(request) {
  const secret = process.env.CRON_SECRET;
  if (!secret || !same(request.headers.get('authorization'), `Bearer ${secret}`, 1)) return new Response('forbidden', { status: 403 });
  const now = Date.now();
  let cursor, removed = 0;
  do {
    const r = await list({ prefix: 'q/', cursor, limit: 1000 });
    const old = r.blobs.filter(b => {
      const age = now - new Date(b.uploadedAt).getTime();
      return b.pathname.includes('/done/') ? age > 7 * 864e5 : age > 864e5;
    });
    if (old.length) { await del(old.map(b => b.url)); removed += old.length; }
    cursor = r.hasMore ? r.cursor : undefined;
  } while (cursor);
  return new Response(`removed ${removed}`);
}
