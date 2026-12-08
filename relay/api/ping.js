import { authorized, deny } from './_auth.js';
export function GET(request) {
  return authorized(request) ? new Response('betterlink-relay 1') : deny();
}
