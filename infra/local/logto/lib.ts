// Shared helpers: .env read/write (gitignored) + Logto HTTP client. Never prints secrets.
import { existsSync, readFileSync, writeFileSync, renameSync } from 'node:fs';
import { randomBytes } from 'node:crypto';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const dir = dirname(fileURLToPath(import.meta.url));
export const envPath = join(dir, '.env');

export function loadEnv(): Record<string, string> {
  const out: Record<string, string> = {};
  if (!existsSync(envPath)) return out;
  for (const line of readFileSync(envPath, 'utf8').split('\n')) {
    const m = line.match(/^([A-Z0-9_]+)=(.*)$/);
    if (m) out[m[1]] = m[2];
  }
  return out;
}

export function saveEnv(env: Record<string, string>) {
  // atomic: write a 0600 temp file (created with mode 0600), then rename over .env
  const tmp = `${envPath}.tmp.${process.pid}.${randomBytes(8).toString('hex')}`;
  writeFileSync(
    tmp,
    Object.entries(env)
      .map(([k, v]) => `${k}=${v}`)
      .join('\n') + '\n',
    { mode: 0o600, flag: 'wx' },
  );
  renameSync(tmp, envPath);
}

export const rand = (n = 24) => randomBytes(n).toString('hex');

export const cfg = () => {
  const env = loadEnv();
  const port = env.LOGTO_PORT ?? '3001';
  return {
    env,
    endpoint: `http://localhost:${port}`,
    apiResource: env.LOGTO_API_RESOURCE ?? 'https://api.snatcherseal.local',
    mgmtResource: 'https://default.logto.app/api',
  };
};

export async function tokenEndpoint(
  endpoint: string,
  basic: [string, string] | null,
  form: Record<string, string>,
): Promise<any> {
  const headers: Record<string, string> = { 'content-type': 'application/x-www-form-urlencoded' };
  if (basic) headers.authorization = 'Basic ' + Buffer.from(`${basic[0]}:${basic[1]}`).toString('base64');
  const r = await fetch(`${endpoint}/oidc/token`, {
    method: 'POST',
    headers,
    body: new URLSearchParams(form),
    signal: AbortSignal.timeout(15000),
  });
  if (!r.ok) throw new Error(`token endpoint ${new URL(endpoint).port} responded ${r.status}`);
  return r.json();
}

export function decodeJwt(t: string): any {
  return JSON.parse(Buffer.from(t.split('.')[1], 'base64url').toString());
}
