#!/usr/bin/env bun
// Proves M2M + user tokens locally. Prints only claims (never tokens/secrets). Exits non-zero on failure.
import { cfg, tokenEndpoint, decodeJwt } from './lib.ts';
const { env, endpoint, apiResource, mgmtResource } = cfg();
const adminEndpoint = `http://localhost:${env.LOGTO_ADMIN_PORT}`;
let fail = 0;
const check = (name: string, ok: boolean, detail = '') => {
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${detail}`);
  if (!ok) fail++;
};
const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

async function m2m(id: string, secret: string) {
  const t = await tokenEndpoint(endpoint, [id, secret], {
    grant_type: 'client_credentials',
    resource: apiResource,
    scope: 'tin',
  });
  return decodeJwt(t.access_token);
}
for (const [n, id, s] of [
  ['tin', env.LOGTO_TIN_CLIENT_ID, env.LOGTO_TIN_CLIENT_SECRET],
  ['helium', env.LOGTO_HELIUM_CLIENT_ID, env.LOGTO_HELIUM_CLIENT_SECRET],
]) {
  const c = await m2m(id, s);
  check(
    `m2m ${n}`,
    same(c.roles, ['tin']) && c.aud === apiResource && c.iss === `${endpoint}/oidc`,
    `roles=${JSON.stringify(c.roles)} aud=${c.aud}`,
  );
}

// revocation: removing the M2M role must drop the claim for freshly minted tokens; always restore
const mgmt0 = await tokenEndpoint(adminEndpoint, [env.LOGTO_MGMT_ID, env.LOGTO_MGMT_SECRET], {
  grant_type: 'client_credentials',
  resource: mgmtResource,
  scope: 'all',
});
const mh = { authorization: `Bearer ${mgmt0.access_token}`, 'content-type': 'application/json' };
const roles = (await (await fetch(`${endpoint}/api/roles?page=1&page_size=100`, { headers: mh })).json()) as any[];
const tinRole = roles.find(r => r.name === 'tin' && r.type === 'MachineToMachine');
const rolePath = `${endpoint}/api/applications/${env.LOGTO_HELIUM_CLIENT_ID}/roles`;
try {
  const del = await fetch(`${rolePath}/${tinRole.id}`, { method: 'DELETE', headers: mh });
  const c = await m2m(env.LOGTO_HELIUM_CLIENT_ID, env.LOGTO_HELIUM_CLIENT_SECRET);
  check(
    'revoked helium has no tin role',
    del.ok && c.aud === apiResource && Array.isArray(c.roles) && !c.roles.includes('tin'),
    `roles=${JSON.stringify(c.roles)}`,
  );
} finally {
  const add = await fetch(rolePath, { method: 'POST', headers: mh, body: JSON.stringify({ roleIds: [tinRole.id] }) });
  const c = await m2m(env.LOGTO_HELIUM_CLIENT_ID, env.LOGTO_HELIUM_CLIENT_SECRET);
  check('restored helium has tin role', add.ok && same(c.roles, ['tin']), `roles=${JSON.stringify(c.roles)}`);
}

// user tokens via official impersonation: management token -> subject token -> token-exchange (site app)
const mt = await tokenEndpoint(adminEndpoint, [env.LOGTO_MGMT_ID, env.LOGTO_MGMT_SECRET], {
  grant_type: 'client_credentials',
  resource: mgmtResource,
  scope: 'all',
});
async function userToken(userId: string) {
  const r = await fetch(`${endpoint}/api/subject-tokens`, {
    method: 'POST',
    headers: { authorization: `Bearer ${mt.access_token}`, 'content-type': 'application/json' },
    body: JSON.stringify({ userId }),
  });
  const { subjectToken } = (await r.json()) as any;
  const t = await tokenEndpoint(endpoint, [env.LOGTO_WEB_APP_ID, env.LOGTO_WEB_APP_SECRET], {
    grant_type: 'urn:ietf:params:oauth:grant-type:token-exchange',
    subject_token: subjectToken,
    subject_token_type: 'urn:ietf:params:oauth:token-type:access_token',
    resource: apiResource,
  });
  return decodeJwt(t.access_token);
}
const a = await userToken(env.LOGTO_ADMIN_USER_ID);
check(
  'user admin',
  a.sub === env.LOGTO_ADMIN_USER_ID && [...a.roles].sort().join() === 'admin,owner' && a.aud === apiResource,
  `roles=${JSON.stringify(a.roles)}`,
);
const u = await userToken(env.LOGTO_TEST_USER_ID);
check(
  'user test',
  u.sub === env.LOGTO_TEST_USER_ID && Array.isArray(u.roles) && u.roles.length === 0 && u.aud === apiResource,
  `roles=${JSON.stringify(u.roles)}`,
);
process.exit(fail ? 1 : 0);
