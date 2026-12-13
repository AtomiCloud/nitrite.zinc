// HTTP smoke against a REAL local zinc, Logto and PostgreSQL.
// Only the seeded local user's profile is created/updated; no booking actions.
// Tokens remain in memory; output contains only test names and status codes.
import { cfg, tokenEndpoint, decodeJwt } from '../../infra/local/logto/lib';

const { env, endpoint, apiResource, mgmtResource } = cfg();
const zinc = 'http://127.0.0.1:9002';
const token = async (prefix: string) =>
  (
    await tokenEndpoint(endpoint, [env[`LOGTO_${prefix}_CLIENT_ID`], env[`LOGTO_${prefix}_CLIENT_SECRET`]], {
      grant_type: 'client_credentials',
      resource: apiResource,
      scope: 'tin',
    })
  ).access_token as string;

const management = await tokenEndpoint(
  `http://localhost:${env.LOGTO_ADMIN_PORT ?? '3002'}`,
  [env.LOGTO_MGMT_ID, env.LOGTO_MGMT_SECRET],
  { grant_type: 'client_credentials', resource: mgmtResource, scope: 'all' },
);
async function userToken(id: string): Promise<string> {
  const response = await fetch(`${endpoint}/api/subject-tokens`, {
    method: 'POST',
    headers: { authorization: `Bearer ${management.access_token}`, 'content-type': 'application/json' },
    body: JSON.stringify({ userId: id }),
  });
  if (!response.ok) throw new Error(`Local subject token request failed (${response.status})`);
  const { subjectToken } = (await response.json()) as { subjectToken: string };
  return (
    await tokenEndpoint(endpoint, [env.LOGTO_WEB_APP_ID, env.LOGTO_WEB_APP_SECRET], {
      grant_type: 'urn:ietf:params:oauth:grant-type:token-exchange',
      subject_token: subjectToken,
      subject_token_type: 'urn:ietf:params:oauth:token-type:access_token',
      resource: apiResource,
    })
  ).access_token;
}

let checks = 0;
async function check(name: string, path: string, bearer: string | null, expected: number, subject?: string) {
  const response = await fetch(`${zinc}/api/v1.0/${path}`, {
    headers: bearer ? { authorization: `Bearer ${bearer}` } : {},
  });
  if (response.status !== expected) throw new Error(`${name}: expected ${expected}, got ${response.status}`);
  if (subject && (await response.text()) !== subject) throw new Error(`${name}: subject mapping failed`);
  console.log(`PASS ${name}: HTTP ${response.status}`);
  checks++;
}

const tin = await token('TIN');
const helium = await token('HELIUM');
const user = await userToken(env.LOGTO_TEST_USER_ID);
const admin = await userToken(env.LOGTO_ADMIN_USER_ID);
for (const [name, jwt] of [
  ['tin', tin],
  ['helium', helium],
] as const) {
  const claims = decodeJwt(jwt);
  if (claims.aud !== apiResource || JSON.stringify(claims.roles) !== '["tin"]') {
    throw new Error(`${name}: incorrect resource or roles`);
  }
  await check(`${name} subject`, 'User/Me', jwt, 200, claims.sub);
  await check(`${name} robot policy and database`, 'Booking/counts', jwt, 200);
  await check(`${name} denied admin`, 'User', jwt, 403);
}
await check('regular user subject', 'User/Me', user, 200, env.LOGTO_TEST_USER_ID);
await check('regular user denied robot', 'Booking/counts', user, 403);
await check('regular user denied admin', 'User', user, 403);
await check('admin database query', 'User', admin, 200);
await check('admin owner query', 'User/partners', admin, 200);
await check('missing bearer', 'Booking/counts', null, 401);
await check('invalid signature', 'Booking/counts', `${tin.split('.').slice(0, 2).join('.')}.AAAA`, 401);

const userPath = `User/${env.LOGTO_TEST_USER_ID}`;
const existing = await fetch(`${zinc}/api/v1.0/User/Me/All`, { headers: { authorization: `Bearer ${user}` } });
if (![200, 404].includes(existing.status)) throw new Error(`Local user lookup failed (${existing.status})`);
const sync = async (name: string, body: object, expected: number, create = false) => {
  const response = await fetch(`${zinc}/api/v1.0/${create ? 'User' : userPath}`, {
    method: create ? 'POST' : 'PUT',
    headers: { authorization: `Bearer ${user}`, 'content-type': 'application/json' },
    body: JSON.stringify({ username: env.LOGTO_TEST_USERNAME, ...body }),
  });
  if (response.status !== expected) throw new Error(`${name}: expected ${expected}, got ${response.status}`);
  if (expected === 200) {
    const profile = (await response.json()) as { roles: string[] };
    if (!Array.isArray(profile.roles) || profile.roles.length !== 0)
      throw new Error(`${name}: incorrect empty role mirror`);
  }
  console.log(`PASS ${name}: HTTP ${response.status}`);
  checks++;
};
await sync('valid token sync', { accessToken: user }, 200, existing.status === 404);
await sync('optional body tokens use bearer roles', {}, 200);
await sync('different subject token rejected', { accessToken: admin }, 401);
const forgedParts = user.split('.');
forgedParts[1] = Buffer.from(JSON.stringify({ ...decodeJwt(user), roles: ['admin'] })).toString('base64url');
await sync('forged role token rejected', { accessToken: forgedParts.join('.') }, 401);
await sync('API token is not a site ID token', { accessToken: user, idToken: user }, 401);
const persisted = await fetch(`${zinc}/api/v1.0/User/Me/All`, { headers: { authorization: `Bearer ${user}` } });
if (!persisted.ok) throw new Error(`Persisted user lookup failed (${persisted.status})`);
const profile = (await persisted.json()) as { principal: { roles: string[] } };
if (!Array.isArray(profile.principal.roles) || profile.principal.roles.length !== 0)
  throw new Error('Rejected sync changed stored roles');
console.log('PASS rejected syncs preserve database role mirror: HTTP 200');
checks++;
console.log(`${checks} local authorization checks passed; no KTMB or live payment calls.`);
