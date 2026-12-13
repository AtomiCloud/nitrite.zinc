# Self-hosted Logto authentication

Zinc validates Logto access JWTs. The site signs users in with OIDC; tin and
helium each exchange their own OAuth client credentials for a zinc token. Logto
stores identities, clients, signing keys and role assignments in its PostgreSQL
database. Zinc continues to store its own user records, wallets and pricing roles.

## Shared contract

| Setting                                    | Local value                              |
| ------------------------------------------ | ---------------------------------------- |
| Logto public endpoint                      | `http://localhost:3001`                  |
| OIDC issuer / zinc authority               | `http://localhost:3001/oidc`             |
| Discovery                                  | `/oidc/.well-known/openid-configuration` |
| Signing keys                               | `/oidc/jwks` (discovered automatically)  |
| Token endpoint                             | `http://localhost:3001/oidc/token`       |
| Zinc API resource indicator / JWT audience | `https://api.snatcherseal.local`         |
| Local zinc URL                             | `http://127.0.0.1:9002`                  |
| Site URL                                   | `http://localhost:3000`                  |

The API resource is an identifier; it does not need to resolve to zinc's HTTP URL.
Every client must request the same resource that zinc validates as its audience.
Issuer comparisons are exact, including scheme, port and `/oidc`, without a trailing slash.
Discovery provides rotating public signing keys; zinc checks signature, issuer,
audience and expiry. HTTPS metadata is required by default, with an explicit local opt-out.
See [Logto API validation](https://docs.logto.io/api-protection/dotnet/aspnet-core).

Zinc's authorization claim remains `roles`, a JSON array of role names in the
**access token**. ASP.NET maps these to `ClaimTypes.Role`; `sub` becomes
`Identity.Name`. OAuth scopes do not implicitly confer roles. Only claims from
the configured issuer count. ID tokens are not zinc API bearer tokens.

| Principal              | Roles                | Existing zinc behavior                                |
| ---------------------- | -------------------- | ----------------------------------------------------- |
| Regular user           | `[]`                 | Own account/bookings and authenticated user endpoints |
| Admin user             | `["admin"]`          | `OnlyAdmin` and `AdminOrTin` endpoints                |
| Owner admin (seeded)   | `["admin", "owner"]` | Admin endpoints plus full history and owner gates     |
| tin M2M application    | `["tin"]`            | `AdminOrTin` and explicit robot guards                |
| helium M2M application | `["tin"]`            | Same robot access; no administrator access            |

`OnlyAdmin` still requires `admin`; `AdminOrTin` still accepts `admin` or `tin`.
Existing owner checks remain case-insensitive. `owner` alone does not imply
`admin`. User `Roles` still mirrors the access token for pricing; admin-managed
`ExtraRoles` (including `partner`) stay in zinc and never grant authorization.
Additional pricing roles can be assigned as Logto user roles; the customizer
preserves their names. Seeding creates the roles used by the current auth gates.

Logto does not emit the required roles automatically. The seed installs two JWT
customizers: user access tokens read `context.user.roles`; client-credentials
tokens map the Logto-verified `tin` permission in `token.scope` to the `tin` role.
The machine role `tin` grants that permission on the zinc resource to both robot
apps. Removing the machine role removes the claim from newly issued tokens;
existing tokens remain valid until expiry (3600 seconds). User tokens use only
user role assignments, never application permissions. Robots request `scope=tin`;
`all` belongs only to the Management API and must not be given to robots.

## Local setup and verification

Run from the zinc repository with Docker, Docker Compose, Bun and .NET 8 available:

```sh
infra/local/logto/up.sh --zinc
bun infra/local/logto/seed.ts
bun infra/local/logto/customizer-test.ts
bun infra/local/logto/verify.ts
bun scripts/local/logto-run.ts
```

With zinc running, use another terminal:

```sh
bun scripts/local/logto-smoke.ts
```

The stack includes Logto 1.46.0, PostgreSQL for Logto, and an optional `zinc`
profile containing a separate zinc PostgreSQL database, Redis and MinIO. Host
ports bind to loopback. Generated passwords and client credentials live only in
`infra/local/logto/.env` (ignored by git, mode 0600). Re-seeding retains app/user
IDs and client secrets. Never print or commit that file.

The seed uses the local database to initialize the admin tenant's management
client secret, then provisions the default tenant through the Management API.
The operator token comes from port 3002, with resource
`https://default.logto.app/api` and scope `all`. This bootstrap is for this isolated
local compose database; do not run it against an existing deployment.

`verify.ts` mints tokens for both robots and both users, and verifies role
revocation and restoration with fresh machine tokens. User verification uses
Logto's official subject-token/token-exchange flow via the site app, following
the existing `alcohol.zinc/scripts/e2e/get-user-token.sh` pattern. It tests real
signed user access tokens without browser automation; it does not test a site's
interactive login or refresh flow. Seeded users can also sign in using username
and password from the ignored env file. The local default sign-in experience
supports username/password with no external email or SMS connector.

`logto-run.ts` strips inherited service configuration, loads local credentials
without printing them, and starts `dotnet run`
with `LANDSCAPE=local`. It migrates the local zinc database, configures local
Redis/MinIO, disables payment background workers, and points payment/SMTP URLs
at loopback. No robot pipeline is started. No KTMB access is involved.
`App.EnablePaymentWorkers` defaults to true in other environments.

The HTTP smoke makes 19 assertions: both robots can query booking
counts (200) and cannot list users (403); the regular user is authenticated (200)
but fails robot/admin gates (403); admin and owner queries succeed (200); missing
and invalid bearers fail (401). It also creates/updates only the seeded test
user's zinc profile, checks empty-role synchronization, and rejects forged,
different-subject and wrong-ID-audience tokens without changing stored roles.
Responses traverse the real database and API.

Stop with `infra/local/logto/down.sh`. Its explicit `--wipe` option deletes only
this compose stack's volumes and ignored local credentials.

## Service environment variables

Zinc supports the existing `Atomi_` configuration prefix and the preferred
`SNATCHERSEAL_` prefix; the latter wins when both are supplied. Double underscores
select nested settings. Charts copy `App/Config` into their API/migration configmaps.

| Zinc variable                                       | Purpose                                      |
| --------------------------------------------------- | -------------------------------------------- |
| `SNATCHERSEAL_AUTH__SETTINGS__ISSUER`               | Full public `/oidc` issuer                   |
| `SNATCHERSEAL_AUTH__SETTINGS__AUDIENCE`             | Zinc resource indicator                      |
| `SNATCHERSEAL_AUTH__SETTINGS__USERAUDIENCE`         | Site app ID; required when syncing ID tokens |
| `SNATCHERSEAL_AUTH__SETTINGS__REQUIREHTTPSMETADATA` | Default true; false for local HTTP           |
| `SNATCHERSEAL_APP__ENABLEPAYMENTWORKERS`            | False in isolated local tests                |

Both tin and helium accept the same auth environment variable names, overriding
their `auth.logto` file configuration:

| Robot variable                       | Purpose                                            |
| ------------------------------------ | -------------------------------------------------- |
| `SNATCHERSEAL_AUTH__TOKEN_ENDPOINT`  | Full `/oidc/token` URL                             |
| `SNATCHERSEAL_AUTH__CLIENT_ID`       | This service's own M2M app ID                      |
| `SNATCHERSEAL_AUTH__CLIENT_SECRET`   | This service's own M2M app secret                  |
| `SNATCHERSEAL_AUTH__RESOURCE`        | Zinc resource indicator                            |
| `SNATCHERSEAL_AUTH__SCOPES`          | Space-separated permissions; `tin` for both robots |
| `SNATCHERSEAL_AUTH__TIMEOUT_SECONDS` | Token request timeout                              |

Map the seed's `LOGTO_TIN_CLIENT_ID`/`LOGTO_TIN_CLIENT_SECRET` to tin's client
variables, and the corresponding `LOGTO_HELIUM_*` values to helium's. Keep these
credentials separate. Clients use HTTP Basic authentication and form fields
`grant_type=client_credentials`, `resource` and `scope=tin`, cache tokens until near expiry,
and obtain replacements using client credentials. These tokens have no refresh token.

## Next.js site integration contract

The seeded `snatcherseal-site` client is a **Traditional** application. Its
`LOGTO_WEB_APP_ID` and `LOGTO_WEB_APP_SECRET` values are in the ignored seed env.
Configure the site server with endpoint `http://localhost:3001`, base URL
`http://localhost:3000`, those app credentials and a separate persistent cookie
encryption secret. Never expose the app/cookie secret through `NEXT_PUBLIC_*`.

Seeded redirect URIs are `http://localhost:3000/callback` and
`http://localhost:3000/auth/callback/logto`; the post-logout URI is
`http://localhost:3000`. Register the exact callback path the chosen SDK actually
uses. For `@logto/next`, set `resources: ['https://api.snatcherseal.local']`, request
`email` in addition to the SDK's standard user scopes, and obtain the resource's
access token for zinc. See the [official Next.js integration](https://docs.logto.io/quick-starts/next-app-router).

For a generic OIDC/Auth.js client, the issuer is the endpoint plus `/oidc`;
request `openid profile email` and optionally `offline_access`. Pass the zinc
`resource` indicator in authorization and token/refresh requests. The seed also
marks zinc as the default API resource to prevent opaque tokens when a generic
client omits the token request's resource. Verify that the resulting API token
has the correct `aud` and `roles` before integrating privileged pages.

Preserve zinc's user create/update token-sync payload (`idToken`, `accessToken`)
and send the resource access token as the request bearer. Zinc validates submitted
tokens against Logto's signing keys, exact issuer, expected audience and expiry,
and requires their subject to match the authenticated bearer. Configure
`Auth.Settings.UserAudience` with the site app ID (different from the API audience).
Validated ID tokens supply email/email verification; the current authenticated
bearer's roles supply the persisted mirror, so an older body token cannot restore
stale privileges. Optional body tokens may be omitted; invalid supplied tokens
return 401. New Logto
subjects differ from old identity IDs: migrating existing users/wallet ownership
requires an explicit identity/data migration, outside this local bootstrap.

## EKS deployment later

Use the existing self-hosted chart in `AtomiCloud/aldehyde.lithium`, particularly
`chart/`, `docs/DEPLOYMENT.md`, `docs/developer/SecretSpec.md` and its management
bootstrap job. This change creates no cloud resources.

Before deployment, provide persistent PostgreSQL, Logto's required `DB_URL`
Secret, persistent signing-key storage/database backups, and chart Redis/storage
configuration as applicable. Configure `app.endpoint`, `app.adminEndpoint` and
TLS ingresses using the chosen domain. Restrict the administration endpoint.
Create zinc's resource, roles, apps and customizers using the same contract;
replace all placeholder hostnames, callback/logout URLs and service env values.
Production metadata validation stays enabled. Distribute each client secret using
the existing chart secret references/`envFromSecret`, not committed YAML.

Changing `ENDPOINT` changes the token issuer. Refresh zinc settings and site
configuration together, and ensure every client can reach discovery and signing
keys. Rotate credentials independently per client and renew tokens after role
changes. The local management secret reset, local test users and impersonation
setup are not an EKS provisioning strategy; adapt the lithium bootstrap instead.

## Known unchanged gap

The tin withdrawer lists withdrawals without a user filter, but zinc's existing
withdrawal search guard requires `admin` for that operation. A `tin`-only token
therefore receives 403, as before; this worker is not deployed in the current
reference production setup. Neither the guard nor robot privileges are widened
by this migration. Enabling that worker needs a separate authorization decision.
