# Local Logto (SnatcherSeal)

Local-only self-hosted Logto 1.46.0 + Postgres, seeded idempotently. No human login needed.

```bash
./up.sh           # logto + postgres, generate .env secrets, seed
./up.sh --zinc    # also zinc deps: Postgres :15432, Redis :16379, MinIO :19000 (profile "zinc")
bun seed.ts       # re-seed only (idempotent)
bun verify.ts     # proves tin/helium M2M + admin/test user tokens (prints claims only)
./down.sh [--wipe]  # stop; --wipe deletes volumes + .env
```

- Issuer `http://localhost:3001/oidc`, admin console `http://localhost:3002`, API resource `https://api.snatcherseal.local` (default resource, no scopes).
- Bootstrap: Logto's DB seed creates management M2M app `m-default` (tenant `admin`); `seed.ts` sets a known secret directly in the local DB, then uses the Management API (token from `:3002/oidc/token`, resource `https://default.logto.app/api`).
- Roles: user roles `admin`, `owner`; M2M role `tin` (assigned to tin + helium apps). Custom JWT claims put `roles: string[]` in user tokens (`context.user.roles`) and machine tokens (`application.customData.roles`).
- Web app `snatcherseal-site` (Traditional): redirects `http://localhost:3000/callback`, `/auth/callback/logto`; post-logout `http://localhost:3000`; token-exchange enabled (used by verify for user tokens).
- All secrets live only in `.env` (gitignored, chmod 600): `LOGTO_TIN_CLIENT_ID/SECRET`, `LOGTO_HELIUM_CLIENT_ID/SECRET`, `LOGTO_WEB_APP_ID/SECRET`, `LOGTO_TEST_USERNAME/PASSWORD`, `LOGTO_ADMIN_USERNAME/PASSWORD`, `LOGTO_MGMT_ID/SECRET`, `ZINC_DB_PASSWORD`, `ZINC_CACHE_PASSWORD`, `ZINC_STORAGE_USER/PASSWORD`.
- User token for a real user: `LOGTO_ADMIN_USER_ID`/`LOGTO_TEST_USER_ID` + token-exchange, see `verify.ts` (same flow as alcohol.zinc `scripts/e2e/get-user-token.sh`).
