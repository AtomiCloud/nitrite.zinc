#!/usr/bin/env bun
// Idempotent Logto seeding for SnatcherSeal local dev. Safe to re-run.
// Bootstrap: Logto's `db seed` creates management M2M app `m-default` (tenant admin) with a random secret
// nobody knows; we set a known secret directly in the local DB (local-only, gitignored .env).
import { $ } from 'bun';
import { cfg, loadEnv, saveEnv, rand, tokenEndpoint } from './lib.ts';

const { env, endpoint, apiResource, mgmtResource } = cfg();
const log = (...a: unknown[]) => console.log('[seed]', ...a);
let dirty = false;
const ensure = (k: string, v: () => string) => {
  if (!env[k]) {
    env[k] = v();
    dirty = true;
  }
};

ensure('LOGTO_PORT', () => '3001');
ensure('LOGTO_ADMIN_PORT', () => '3002');
ensure('LOGTO_API_RESOURCE', () => apiResource);
ensure('LOGTO_MGMT_ID', () => 'm-default');
ensure('LOGTO_MGMT_SECRET', () => rand(16));
ensure('LOGTO_TEST_USERNAME', () => 'testuser');
ensure('LOGTO_TEST_PASSWORD', () => rand(12) + 'Aa1!');
ensure('LOGTO_ADMIN_USERNAME', () => 'adminuser');
ensure('LOGTO_ADMIN_PASSWORD', () => rand(12) + 'Aa1!');
if (dirty) saveEnv(env);

// wait for Logto
let up = false;
for (let i = 0; i < 90; i++) {
  try {
    if ((await fetch(`${endpoint}/oidc/.well-known/openid-configuration`)).ok) {
      up = true;
      break;
    }
  } catch {}
  await Bun.sleep(2000);
}
if (!up) throw new Error('logto not reachable');
// SQL goes via stdin (never argv); on failure all psql output is discarded: fixed, status-only error.
async function psql(sql: string, op: string, flags: string[] = ['-q']): Promise<string> {
  const p = Bun.spawn(
    [
      'docker',
      'compose',
      'exec',
      '-T',
      'postgres',
      'psql',
      '-v',
      'ON_ERROR_STOP=1',
      '-U',
      'postgres',
      '-d',
      'logto',
      ...flags,
    ],
    {
      cwd: import.meta.dir,
      stdin: 'pipe',
      stdout: 'pipe',
      stderr: 'pipe',
    },
  );
  p.stdin.write(sql + '\n');
  await p.stdin.end();
  const [out, , code] = await Promise.all([new Response(p.stdout).text(), new Response(p.stderr).text(), p.exited]);
  if (code !== 0) throw new Error(`db step failed: ${op} (exit ${code})`);
  return out;
}
// 1. Bootstrap: force known secret on the management app (idempotent)
if (!/^[0-9a-f]{16,64}$/.test(env.LOGTO_MGMT_SECRET))
  throw new Error('LOGTO_MGMT_SECRET must be 16-64 lowercase hex chars');
const sql = `update applications set secret='${env.LOGTO_MGMT_SECRET}' where tenant_id='admin' and id='m-default'`;
await psql(sql, 'bootstrap management secret');
log('management app secret set');

const adminEndpoint = `http://localhost:${env.LOGTO_ADMIN_PORT}`;
const mt = await tokenEndpoint(adminEndpoint, [env.LOGTO_MGMT_ID, env.LOGTO_MGMT_SECRET], {
  grant_type: 'client_credentials',
  resource: mgmtResource,
  scope: 'all',
});

async function api(method: string, path: string, body?: unknown, okStatuses: number[] = []) {
  const r = await fetch(`${endpoint}/api${path}`, {
    method,
    headers: { authorization: `Bearer ${mt.access_token}`, 'content-type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const txt = await r.text();
  if (!r.ok && !okStatuses.includes(r.status)) throw new Error(`${method} ${path} -> ${r.status}`);
  return txt ? JSON.parse(txt) : null;
}
const list = (p: string) => api('GET', `${p}${p.includes('?') ? '&' : '?'}page=1&page_size=100`) as Promise<any[]>;

// 2. API resource
let res = (await list('/resources')).find(r => r.indicator === apiResource);
if (!res)
  res = await api('POST', '/resources', { name: 'SnatcherSeal API (zinc)', indicator: apiResource, isDefault: true });
if (!res.isDefault) await api('PATCH', `/resources/${res.id}/is-default`, { isDefault: true });
log('api resource', apiResource);

// 3. Roles. User roles (admin, owner, tin) and M2M role (tin-m2m-... names must be unique per tenant)
async function role(name: string, type: 'User' | 'MachineToMachine', description: string) {
  let r = (await list('/roles')).find(x => x.name === name);
  if (!r) r = await api('POST', '/roles', { name, type, description });
  return r;
}
const rAdmin = await role('admin', 'User', 'zinc admin (OnlyAdmin / AdminOrTin policies)');
const rOwner = await role('owner', 'User', 'zinc owner: full analysis/P&L history');
const rTinM2M = await role('tin', 'MachineToMachine', 'machine role for tin/helium (AdminOrTin policy)');
// zinc resource permission "tin", attached to the M2M role; the client-credentials customizer derives roles from granted scope
let tinScope = ((await list(`/resources/${res.id}/scopes`)) as any[]).find(x => x.name === 'tin');
if (!tinScope)
  tinScope = await api('POST', `/resources/${res.id}/scopes`, {
    name: 'tin',
    description: 'machine access for tin/helium',
  });
const roleScopes = (await api('GET', `/roles/${rTinM2M.id}/scopes?page=1&page_size=100`)) as any[];
if (!roleScopes.some(x => x.id === tinScope.id))
  await api('POST', `/roles/${rTinM2M.id}/scopes`, { scopeIds: [tinScope.id] });
log('roles', rAdmin.name, rOwner.name, rTinM2M.name);

// 4. Applications
async function app(name: string, type: string, extra: object = {}) {
  let a = (await list('/applications')).find(x => x.name === name);
  if (!a) a = await api('POST', '/applications', { name, type, ...extra });
  else if (Object.keys(extra).length) a = await api('PATCH', `/applications/${a.id}`, extra);
  return a;
}
const site = await app('snatcherseal-site', 'Traditional', {
  description: 'SnatcherSeal Next.js site',
  customClientMetadata: { allowTokenExchange: true },
  oidcClientMetadata: {
    redirectUris: ['http://localhost:3000/callback', 'http://localhost:3000/auth/callback/logto'],
    postLogoutRedirectUris: ['http://localhost:3000'],
  },
});
const tin = await app('snatcherseal-tin', 'MachineToMachine', { description: 'tin ticket robot' });
const helium = await app('snatcherseal-helium', 'MachineToMachine', { description: 'helium scraper' });

// M2M role assignment (customData.roles grant removed: roles now come from granted scope)
for (const m of [tin, helium]) {
  const have = (await api('GET', `/applications/${m.id}/roles?page=1&page_size=100`)) as any[];
  if (!have.some(r => r.id === rTinM2M.id)) await api('POST', `/applications/${m.id}/roles`, { roleIds: [rTinM2M.id] });
  await api('PATCH', `/applications/${m.id}`, { customData: {} });
}

// 5. Users
async function user(username: string, password: string, roles: string[]) {
  let u = (await list(`/users?search=${username}`)).find(x => x.username === username);
  if (!u) u = await api('POST', '/users', { username, password, name: username });
  else await api('PATCH', `/users/${u.id}/password`, { password });
  if (roles.length) {
    const have = (await api('GET', `/users/${u.id}/roles?page=1&page_size=100`)) as any[];
    const need = roles.filter(id => !have.some(r => r.id === id));
    if (need.length) await api('POST', `/users/${u.id}/roles`, { roleIds: need });
  }
  return u;
}
const testUser = await user(env.LOGTO_TEST_USERNAME, env.LOGTO_TEST_PASSWORD, []);
const adminUser = await user(env.LOGTO_ADMIN_USERNAME, env.LOGTO_ADMIN_PASSWORD, [rAdmin.id, rOwner.id]);
log('users', testUser.username, adminUser.username);

// 6. Custom JWT claims: `roles` array for users + machines
const userScript = `const getCustomJwtClaims = async ({ token, context, environmentVariables, api }) => {
  const roles = ((context && context.user && context.user.roles) || []).map((r) => r.name);
  return { roles };
};`;
const m2mScript = `const getCustomJwtClaims = async ({ token, context, environmentVariables, api }) => {
  const scopes = String((token && token.scope) || '').split(' ').filter(Boolean);
  return { roles: scopes.includes('tin') ? ['tin'] : [] };
};`;
await api('PUT', '/configs/jwt-customizer/access-token', { script: userScript });
await api('PUT', '/configs/jwt-customizer/client-credentials', { script: m2mScript });
log('custom jwt claims set');

// 7. Persist generated ids/secrets (gitignored .env)
const secretOf = async (id: string) => {
  const v = (
    await psql(`select secret from applications where tenant_id='default' and id='${id}'`, 'read app secret', ['-At'])
  ).trim();
  if (!v) throw new Error('db step failed: read app secret (empty)');
  return v;
};
Object.assign(env, {
  LOGTO_WEB_APP_ID: site.id,
  LOGTO_WEB_APP_SECRET: await secretOf(site.id),
  LOGTO_TIN_CLIENT_ID: tin.id,
  LOGTO_TIN_CLIENT_SECRET: await secretOf(tin.id),
  LOGTO_HELIUM_CLIENT_ID: helium.id,
  LOGTO_HELIUM_CLIENT_SECRET: await secretOf(helium.id),
  LOGTO_TEST_USER_ID: testUser.id,
  LOGTO_ADMIN_USER_ID: adminUser.id,
});
saveEnv(env);
log('done; secrets written to infra/local/logto/.env (gitignored)');
