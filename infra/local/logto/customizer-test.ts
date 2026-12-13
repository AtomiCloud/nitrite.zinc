#!/usr/bin/env bun
// Exercises Logto's JWT customizer /test endpoint for both scripts. Prints only claim results.
import { cfg, tokenEndpoint } from './lib.ts';
const { env, endpoint, mgmtResource } = cfg();
const mt = await tokenEndpoint(`http://localhost:${env.LOGTO_ADMIN_PORT}`, [env.LOGTO_MGMT_ID, env.LOGTO_MGMT_SECRET], {
  grant_type: 'client_credentials',
  resource: mgmtResource,
  scope: 'all',
});
const get = async (p: string) =>
  (
    await fetch(`${endpoint}/api${p}`, { headers: { authorization: `Bearer ${mt.access_token}` } })
  ).json() as Promise<any>;
const cur = await Promise.all([
  get('/configs/jwt-customizer/access-token'),
  get('/configs/jwt-customizer/client-credentials'),
]);
let fail = 0;
async function t(tokenType: string, script: string, context: object, want: string[], token: object = {}) {
  const r = await fetch(`${endpoint}/api/configs/jwt-customizer/test`, {
    method: 'POST',
    headers: { authorization: `Bearer ${mt.access_token}`, 'content-type': 'application/json' },
    body: JSON.stringify({ tokenType, token, script, context, environmentVariables: {} }),
  });
  const j: any = await r.json().catch(() => ({}));
  const ok = r.ok && JSON.stringify(j.roles) === JSON.stringify(want);
  console.log(ok ? 'PASS' : 'FAIL', tokenType, 'status', r.status, 'roles', JSON.stringify(j.roles));
  if (!ok) fail++;
}
await t(
  'access-token',
  cur[0].script,
  {
    user: {
      roles: [
        { id: '1', name: 'admin', description: 'd', scopes: [] },
        { id: '2', name: 'owner', description: 'd', scopes: [] },
      ],
    },
  },
  ['admin', 'owner'],
);
await t('access-token', cur[0].script, { user: { roles: [] } }, []);
await t('client-credentials', cur[1].script, { application: {} }, ['tin'], { scope: 'tin' });
await t('client-credentials', cur[1].script, { application: {} }, [], { scope: '' });
process.exit(fail ? 1 : 0);
