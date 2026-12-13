// Host-run zinc against the isolated local compose stack; never starts robots.
import { resolve } from 'node:path';
import { cfg, rand, saveEnv } from '../../infra/local/logto/lib';

const { env, endpoint, apiResource } = cfg();
for (const key of ['ZINC_DB_PASSWORD', 'ZINC_CACHE_PASSWORD', 'ZINC_STORAGE_USER', 'ZINC_STORAGE_PASSWORD']) {
  if (!env[key]) throw new Error(`Missing ${key}; run infra/local/logto/up.sh --zinc first`);
}
if (!env.ZINC_ENCRYPTION_SECRET) {
  env.ZINC_ENCRYPTION_SECRET = rand(16);
  saveEnv(env);
}
const appEnv: Record<string, string> = {
  LANDSCAPE: 'local',
  SNATCHERSEAL_ENCRYPTION__SECRET: env.ZINC_ENCRYPTION_SECRET,
  SNATCHERSEAL_DATABASE__MAIN__PASSWORD: env.ZINC_DB_PASSWORD,
  SNATCHERSEAL_CACHE__MAIN__PASSWORD: env.ZINC_CACHE_PASSWORD,
  SNATCHERSEAL_CACHE__STREAM__PASSWORD: env.ZINC_CACHE_PASSWORD,
  SNATCHERSEAL_BLOCKSTORAGE__MAIN__ACCESSKEY: env.ZINC_STORAGE_USER,
  SNATCHERSEAL_BLOCKSTORAGE__MAIN__SECRETKEY: env.ZINC_STORAGE_PASSWORD,
  SNATCHERSEAL_AUTH__SETTINGS__ISSUER: `${endpoint}/oidc`,
  SNATCHERSEAL_AUTH__SETTINGS__AUDIENCE: apiResource,
  SNATCHERSEAL_AUTH__SETTINGS__USERAUDIENCE: env.LOGTO_WEB_APP_ID,
  SNATCHERSEAL_KESTREL__ENDPOINTS__HTTP__URL: 'http://127.0.0.1:9002',
};
const child = Bun.spawn(['dotnet', 'run', '--no-launch-profile', '--project', 'App'], {
  cwd: resolve(import.meta.dir, '../..'),
  // A developer may have production service variables exported in their shell.
  // Local settings must not inherit either supported app configuration prefix.
  env: {
    ...Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^(atomi_|snatcherseal_)/i.test(key))),
    ...appEnv,
  },
  stdin: 'inherit',
  stdout: 'inherit',
  stderr: 'inherit',
});
for (const signal of ['SIGINT', 'SIGTERM'] as const) process.on(signal, () => child.kill(signal));
process.exit(await child.exited);
