## [1.89.5](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.89.4...v1.89.5) (2026-12-19)


### 🐛 Bug Fixes 🐛

* **user:** never cascade bookings; own title for user_has_records ([#56](https://github.com/AtomiCloud/nitrite.zinc/issues/56)) ([b76c691](https://github.com/AtomiCloud/nitrite.zinc/commit/b76c6910ca69a5ef539553e6f9ddcdf14f98cb02))

## [1.89.4](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.89.3...v1.89.4) (2026-12-19)


### 🐛 Bug Fixes 🐛

* **user:** refuse a blocked hard delete with 409 user_has_records ([#55](https://github.com/AtomiCloud/nitrite.zinc/issues/55)) ([e7357b6](https://github.com/AtomiCloud/nitrite.zinc/commit/e7357b6bd313443b7f3fc49bfce8dba88bdb7eb1))

## [1.89.3](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.89.2...v1.89.3) (2026-12-19)


### 🐛 Bug Fixes 🐛

* **pricing:** round the final price to whole cents ([#54](https://github.com/AtomiCloud/nitrite.zinc/issues/54)) ([58f26ba](https://github.com/AtomiCloud/nitrite.zinc/commit/58f26ba305f0b5bb8766dbb71c2bebeca936d6c3))

## [1.89.2](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.89.1...v1.89.2) (2026-12-19)


### 🐛 Bug Fixes 🐛

* **validation:** reject sub-cent money inputs with a 400 ([#53](https://github.com/AtomiCloud/nitrite.zinc/issues/53)) ([70d6c65](https://github.com/AtomiCloud/nitrite.zinc/commit/70d6c650522b5625181e555324032e906e1fa430))

## [1.89.1](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.89.0...v1.89.1) (2026-12-19)


### 🐛 Bug Fixes 🐛

* **airwallex:** send every amount with exactly two decimals ([#52](https://github.com/AtomiCloud/nitrite.zinc/issues/52)) ([8db15c7](https://github.com/AtomiCloud/nitrite.zinc/commit/8db15c798dc3bfe64f5570da9a339221cf7639c3))

## [1.89.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.88.0...v1.89.0) (2026-12-19)


### ✨ Features ✨

* **payment:** GET Payment/features reports multiTripSubmit (cart gate) ([#44](https://github.com/AtomiCloud/nitrite.zinc/issues/44)) ([5d39f7e](https://github.com/AtomiCloud/nitrite.zinc/commit/5d39f7e1f9f0e4fed0cb8f9dd86df66a648bd978))
* **booking:** multi-slot booking (one booking, up to 3 same-day times) ([#51](https://github.com/AtomiCloud/nitrite.zinc/issues/51)) ([90b4280](https://github.com/AtomiCloud/nitrite.zinc/commit/90b4280884e0d12ad547ccdad32e5f216185217f))
* **paynow:** send PayNow booking refunds by PayNow transfer, with refund emails ([#50](https://github.com/AtomiCloud/nitrite.zinc/issues/50)) ([cf4a2e7](https://github.com/AtomiCloud/nitrite.zinc/commit/cf4a2e7b1de7b1dc4c41e5f9ea04a92cc88e528e))

## [1.88.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.87.0...v1.88.0) (2026-12-19)


### ✨ Features ✨

* **smtp:** optional FromEmailAddressIdentityArn for delegated SES sending ([#42](https://github.com/AtomiCloud/nitrite.zinc/issues/42)) ([caa17db](https://github.com/AtomiCloud/nitrite.zinc/commit/caa17db16303bcd6b6474c1cb4873c388d732e9a))
* **paynow:** pay for 1..N bookings with one PayNow QR (order, intent, webhook, expiry, receipt) ([#47](https://github.com/AtomiCloud/nitrite.zinc/issues/47)) ([be54c5b](https://github.com/AtomiCloud/nitrite.zinc/commit/be54c5b7fb60cc3b17399f55cbc82a3014b4a061))


### 🐛 Bug Fixes 🐛

* **cards:** abandoned card setups do not use the daily allowance ([#48](https://github.com/AtomiCloud/nitrite.zinc/issues/48)) ([0ee2a0f](https://github.com/AtomiCloud/nitrite.zinc/commit/0ee2a0f71f76827e8e805411a6267d559ee61d11))

## [1.87.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.86.0...v1.87.0) (2026-12-19)


### ✨ Features ✨

* **payment:** Airwallex TargetLandscape defaults to App:Landscape ([#41](https://github.com/AtomiCloud/nitrite.zinc/issues/41)) ([548f274](https://github.com/AtomiCloud/nitrite.zinc/commit/548f274da3f6723b75b85cfecff863095f32ca61))

## [1.86.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.85.0...v1.86.0) (2026-12-19)


### ✨ Features ✨

* **chart:** optional checksum/config annotation so config-only changes roll zinc-api ([#46](https://github.com/AtomiCloud/nitrite.zinc/issues/46)) ([5efe7a7](https://github.com/AtomiCloud/nitrite.zinc/commit/5efe7a7d23562df901463cf263675bda5b54699c))
* **paynow:** PayNow payout profile (legal name + SG mobile) with PII masking ([#45](https://github.com/AtomiCloud/nitrite.zinc/issues/45)) ([d44f6c0](https://github.com/AtomiCloud/nitrite.zinc/commit/d44f6c06b0f24faa935123f370cb2b8b1dcab0da))
* **config:** SMTP/SES real-relay landscapes from App:SmtpRelayLandscapes (default raichu) ([#40](https://github.com/AtomiCloud/nitrite.zinc/issues/40)) ([ff62ef2](https://github.com/AtomiCloud/nitrite.zinc/commit/ff62ef2e3d8c9b1a390ba667ff8ece049a6887d4))


### 🧪 Tests 🧪

* **pii:** staff own passengers unmasked, others' masked ([#43](https://github.com/AtomiCloud/nitrite.zinc/issues/43)) ([827e9a3](https://github.com/AtomiCloud/nitrite.zinc/commit/827e9a30a0f6a124391f5c1c9e6664f7757309a6))

## [1.85.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.84.0...v1.85.0) (2026-12-19)


### ✨ Features ✨

* AWS SES email transport + verified-address-only emails ([#39](https://github.com/AtomiCloud/nitrite.zinc/issues/39)) ([5b1f6be](https://github.com/AtomiCloud/nitrite.zinc/commit/5b1f6befac019292fc6c6d39dec5f046779c28e4))

## [1.84.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.83.1...v1.84.0) (2026-12-18)


### ✨ Features ✨

* **user:** delete the Logto sign-in account when a user is erased ([#38](https://github.com/AtomiCloud/nitrite.zinc/issues/38)) ([3390012](https://github.com/AtomiCloud/nitrite.zinc/commit/33900129e5116ed6d19a05019a372f7f1c36b4d8))

## [1.83.1](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.83.0...v1.83.1) (2026-12-18)


### 🐛 Bug Fixes 🐛

* **payout:** payout.transfer.* webhook poke + phone_number PayNow routing (flags off) ([#37](https://github.com/AtomiCloud/nitrite.zinc/issues/37)) ([1d68942](https://github.com/AtomiCloud/nitrite.zinc/commit/1d68942a1db56c63230555c69085ef30ea94710e))

## [1.83.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.82.0...v1.83.0) (2026-12-18)


### ✨ Features ✨

* mask PII for staff with audited reveal ([#36](https://github.com/AtomiCloud/nitrite.zinc/issues/36)) ([e15c572](https://github.com/AtomiCloud/nitrite.zinc/commit/e15c572357a8638db45d982ac9af14918e7979c4))

## [1.82.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.81.0...v1.82.0) (2026-12-17)


### ✨ Features ✨

* user marketing consent (opt-in, DurianCloud network) ([#35](https://github.com/AtomiCloud/nitrite.zinc/issues/35)) ([8b8aa93](https://github.com/AtomiCloud/nitrite.zinc/commit/8b8aa93a2e3ae413f091210d3b9aa3e87c13a97f))

## [1.81.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.80.3...v1.81.0) (2026-12-17)


### ✨ Features ✨

* **card:** save a card on Airwallex's hosted page (amount-0 intent, forced 3DS) ([#33](https://github.com/AtomiCloud/nitrite.zinc/issues/33)) ([646a879](https://github.com/AtomiCloud/nitrite.zinc/commit/646a8798cbd7bda83b533bdb1622947c1d2d71a1))

## [1.80.3](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.80.2...v1.80.3) (2026-12-17)


### 🐛 Bug Fixes 🐛

* **card:** read the 3DS outcome from the consent's initial payment attempt; Require3ds flag; refuse a card setup for an unregistered user before any gateway call ([#32](https://github.com/AtomiCloud/nitrite.zinc/issues/32)) ([227960b](https://github.com/AtomiCloud/nitrite.zinc/commit/227960bd3938605bdec30220ed4a63feaeb5236b))

## [1.80.2](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.80.1...v1.80.2) (2026-12-16)


### 🐛 Bug Fixes 🐛

* **ci:** vendor the Bitnami charts; images from mirror.gcr.io, not Docker Hub ([#31](https://github.com/AtomiCloud/nitrite.zinc/issues/31)) ([c645601](https://github.com/AtomiCloud/nitrite.zinc/commit/c645601b541d19cb5b54b014f5594538ba07498b)), closes [nitrite.argon#35](https://github.com/AtomiCloud/nitrite.argon/issues/35)

## [1.80.1](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.80.0...v1.80.1) (2026-12-16)


### 🐛 Bug Fixes 🐛

* **card:** refund follow-ups 2 (review of [#28](https://github.com/AtomiCloud/nitrite.zinc/issues/28)/[#27](https://github.com/AtomiCloud/nitrite.zinc/issues/27)) ([#30](https://github.com/AtomiCloud/nitrite.zinc/issues/30)) ([108e2c7](https://github.com/AtomiCloud/nitrite.zinc/commit/108e2c7216d03a0aa2babdca433da80073ba5341))

## [1.80.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.79.1...v1.80.0) (2026-12-16)


### ✨ Features ✨

* **booking:** idempotent purchase + card payment summary on booking reads ([#27](https://github.com/AtomiCloud/nitrite.zinc/issues/27)) ([52f3ac1](https://github.com/AtomiCloud/nitrite.zinc/commit/52f3ac17e921c00e83f72aec7b7c5e128f9a3685))

## [1.79.1](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.79.0...v1.79.1) (2026-12-16)


### 🐛 Bug Fixes 🐛

* **card:** pending provider refunds are not final; entitlement_changed retry recomputes; termination email shows the amount sent; wallet-only 40001 retry tested ([#28](https://github.com/AtomiCloud/nitrite.zinc/issues/28)) ([fcce42d](https://github.com/AtomiCloud/nitrite.zinc/commit/fcce42d58768b7f28f8ccc6cb8fa33d47337baba))

## [1.79.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.78.0...v1.79.0) (2026-12-16)


### ✨ Features ✨

* **card:** refund to the card after KTMB confirms a cancel (WP7) ([#26](https://github.com/AtomiCloud/nitrite.zinc/issues/26)) ([c96cc5c](https://github.com/AtomiCloud/nitrite.zinc/commit/c96cc5ca9684a765e4e41e9b78b9e2874d25f8dd))

## [1.78.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.77.0...v1.78.0) (2026-12-16)


### ✨ Features ✨

* **booking:** quote and atomically submit separate card bookings ([#19](https://github.com/AtomiCloud/nitrite.zinc/issues/19)) ([a409d4d](https://github.com/AtomiCloud/nitrite.zinc/commit/a409d4db4e2019babb034b0fecb271b2ed837bdf))

## [1.77.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.76.0...v1.77.0) (2026-12-16)


### ✨ Features ✨

* **card:** capture on complete, void on every exit, capture worker (WP6) ([#18](https://github.com/AtomiCloud/nitrite.zinc/issues/18)) ([dc944a1](https://github.com/AtomiCloud/nitrite.zinc/commit/dc944a1e59ae31b29e4fc3bd28c4a64cfa15ee10))

## [1.76.0](https://github.com/AtomiCloud/nitrite.zinc/compare/v1.75.2...v1.76.0) (2026-12-16)


### 📜 Documentation 📜

* contributor MDX docs, Logto as auth feature, domain vocabulary, commit conventions ([43c2579](https://github.com/AtomiCloud/nitrite.zinc/commit/43c25799c2d21cb914ba4c14544b9ed07f948cb4))
* module subtrees for booking, payment, schedule, withdrawal (ZINC-22) ([0357de3](https://github.com/AtomiCloud/nitrite.zinc/commit/0357de3e14ee081a3c8f6df35ad596eaca93617b))
* tidy CLAUDE.md contributor docs section ([e5792fe](https://github.com/AtomiCloud/nitrite.zinc/commit/e5792fe39e7eba062e4cb9175dc404b642c20574))


### ✨ Features ✨

* **cards:** card bookings (CARD-V1 WP5) - guarded authorise-and-buy, charge reconciler, wipe-safe deletion jobs, privacy hardening ([c1cef17](https://github.com/AtomiCloud/nitrite.zinc/commit/c1cef17db48cec68debe3a9fcd3def33301698d0))
* **cards:** card on file (CARD-V1 WP4) - customers, saved cards, setup/complete/remove/reactivate, signed email token, wipe-safe consent revocation ([d5773bf](https://github.com/AtomiCloud/nitrite.zinc/commit/d5773bfbc55b9471b68c28f43467ead797b59e72))
* deploy readiness (BlockStorage AWS chain, settings drift check, Encryption:Secret) ([b18daa4](https://github.com/AtomiCloud/nitrite.zinc/commit/b18daa45e79af7d37b90626c300345b63723e6dc))
* **payments:** fake Airwallex server + card client calls (CARD-V1 WP2) ([93d91bd](https://github.com/AtomiCloud/nitrite.zinc/commit/93d91bded8bee218f84efb4f212d68e4e434c35f))
* **brand:** rebrand BunnyBooker -> SnatcherSeal, single configurable Brand settings block ([d9f8071](https://github.com/AtomiCloud/nitrite.zinc/commit/d9f807141f9af223240a34ac6454674125d14bf7))
* **auth:** replace Descope with self-hosted Logto ([e8d2396](https://github.com/AtomiCloud/nitrite.zinc/commit/e8d2396c74229cf08de381996a1100e02a3c77a0))
* **payments:** wallet/card feature flags + GET Payment/features (CARD-V1 WP3) ([156472c](https://github.com/AtomiCloud/nitrite.zinc/commit/156472cbd33e22a9e3ca39b1e6532363b0a5b389))


### 🐛 Bug Fixes 🐛

* **cards:** a disabled verdict for an already-declined card persists with reason consent_disabled ([aa54fda](https://github.com/AtomiCloud/nitrite.zinc/commit/aa54fda61f63b48e0c5a16a2723bcd31fcec9b24))
* **cards:** all consent decisions under the user lock; append-only consent ledger; sticky disabled verdict, disabled card becomes Invalid; legacy Activate/Fail removed ([6b036e6](https://github.com/AtomiCloud/nitrite.zinc/commit/6b036e655d7132138b9f0e434978a2d0b9d53c68))
* chart appSettings overrides win for every type (false/0/empty) ([#23](https://github.com/AtomiCloud/nitrite.zinc/issues/23)) ([c157ca2](https://github.com/AtomiCloud/nitrite.zinc/commit/c157ca22c74d4d68379d9bc41bb902700a0375bd))
* **payments:** harden Airwallex webhook router (CARD-V1 WP1) ([5c0b2b7](https://github.com/AtomiCloud/nitrite.zinc/commit/5c0b2b70f631ef0c50ef837205ae503cf4e2ef40))
* **payments:** legacy-on/card-off defaults, gate paid priority boost, WebhookKey MinLength(16) ([a1d9a9d](https://github.com/AtomiCloud/nitrite.zinc/commit/a1d9a9d2e0cfad6ee6c983a359b2a3adcc4f64ef))
* **dev:** make Logto startup and teardown portable ([b4b7fbf](https://github.com/AtomiCloud/nitrite.zinc/commit/b4b7fbf94632eee4f82e8657f1fd329a30931cf5))
* **cards:** MarkInvalid joins the caller's transaction scope when there is one ([165bced](https://github.com/AtomiCloud/nitrite.zinc/commit/165bced94588737b31f46ac2c11c4deeaf136303))
* **infra:** migration job honours the shutdown contract (ZINC-N01) ([9f1e19b](https://github.com/AtomiCloud/nitrite.zinc/commit/9f1e19b9fe90c07229f48919af7be3c1b5da3fab))
* migration Job readiness + SIGTERM fixture (ZINC-N01), booking instants as DateTimeOffset (ZINC-18) ([d66fc10](https://github.com/AtomiCloud/nitrite.zinc/commit/d66fc10caadd7903dc9e8936e872674597765a94))
* **payments:** never echo the expected webhook signature ([76d0a5d](https://github.com/AtomiCloud/nitrite.zinc/commit/76d0a5dc7b0292f3418ca452d6ed669e4ca9b8ed))
* **infra:** preStop, termination grace, durian.cloud pod labels, OTEL downward API, cluster zone ([2083073](https://github.com/AtomiCloud/nitrite.zinc/commit/20830734cd0c6d851ab5981931329d4c66124d9a))
* **payments:** reconcile duplicate/invalid-status, deadline-bound auth, in-flight idempotency, both decline contracts ([ee7a422](https://github.com/AtomiCloud/nitrite.zinc/commit/ee7a4227ec7abd47b8d88011bdcfe20909ab71f3))
* **di:** register extracted domain behaviours ([5eb58f3](https://github.com/AtomiCloud/nitrite.zinc/commit/5eb58f38041a2e4162015e28bb653126a4f4688d))
* **cards:** replaced and refused ticket PDFs are queued durably; erased accounts leave the ticket repair worklist ([0e014ee](https://github.com/AtomiCloud/nitrite.zinc/commit/0e014ee81641eb817ed88fe380495bec9e42bf6b))
* round-2 audit core (ZINC-03/04/06/11, N02, N03) ([e6a52ef](https://github.com/AtomiCloud/nitrite.zinc/commit/e6a52ef31e722bbf2829307a13fec7987ed66407))
* round-3 audit core (ZINC-03/04/11, N02, N03, R3-01) ([1fedc0c](https://github.com/AtomiCloud/nitrite.zinc/commit/1fedc0c192ce40b192e00820e4a776a56fe9a55f))
* round-4 audit (ZINC-03/04/11, N02, N03, R4-01) ([1959afb](https://github.com/AtomiCloud/nitrite.zinc/commit/1959afbfee82164572dea8487224fb00fc24cf6c))
* round-5 audit (ZINC-03/04/11, N02, R5-01) + machine refund/worklist routes ([bf5ec37](https://github.com/AtomiCloud/nitrite.zinc/commit/bf5ec37e64060bb8a542ee5e43a1725c62aa05ba))
* round-6 audit (ZINC-04/11, R5-01, R6-01) ([621b4cb](https://github.com/AtomiCloud/nitrite.zinc/commit/621b4cb4831bfa02ff4775cf6d155858ff19d8e9))
* round-7 audit (ZINC-04/11, R7-01, R7-02) ([e9d346c](https://github.com/AtomiCloud/nitrite.zinc/commit/e9d346c2fb80b86f49318c10c0c4841ea1123e4a))
* round-8 audit (ZINC-11, R8-01..04) ([6c43d2e](https://github.com/AtomiCloud/nitrite.zinc/commit/6c43d2e7ca95552c5e85803b246220ec85534bbc))
* round-9 audit (R8-03, R8-04, R9-02 ticket deletion, R9-05) ([a0788cb](https://github.com/AtomiCloud/nitrite.zinc/commit/a0788cb8d376b7d976f8d04b94cffaf188e77ee3))
* **domain:** rules-audit domain fixes (ZINC-16/18/19/20/21) ([891ea8f](https://github.com/AtomiCloud/nitrite.zinc/commit/891ea8ffa131e6266e560e64fb4e830c165d1865))
* **domain:** rules-audit round 2 domain fixes (ZINC-16/18/20) ([33bf996](https://github.com/AtomiCloud/nitrite.zinc/commit/33bf9969435427c0a268efa9d23f23e69e54bc8b))
* rules-audit safety fences, SIGTERM drain, error portal origin, telemetry identity, per-tier reports (ZINC-03/04/06/07/10/15) ([710943a](https://github.com/AtomiCloud/nitrite.zinc/commit/710943ac3654340bfcc5fbd15b78a7bb215c7c52))
* **cards:** ticket deletion drain decisions are single statements guarded by the job generation; reopen bumps it ([848a533](https://github.com/AtomiCloud/nitrite.zinc/commit/848a5337cd78f61c37fe15a2a3339293c9f2f6b7))
* **cards:** ticket deletion job upsert is one atomic INSERT .. ON CONFLICT statement ([de50506](https://github.com/AtomiCloud/nitrite.zinc/commit/de505067e44f12da0a8192262a8422afe3864dea))
* **cards:** ticket deletion jobs are keyed per object; replacement and wipe reopen them; a used candidate's row is dropped ([e31dad0](https://github.com/AtomiCloud/nitrite.zinc/commit/e31dad0815b4ba6b619870c4df95a5cda360d996))
* **cards:** ticket references are written under the user lock and refused for wiped users; refused PDFs are dropped ([bf4eaa9](https://github.com/AtomiCloud/nitrite.zinc/commit/bf4eaa9a7a60fc9af7e4b708af60dacba862489f))
* **payments:** verify webhook HMAC on raw bytes, ack with 200, idempotent deposit replay ([328878d](https://github.com/AtomiCloud/nitrite.zinc/commit/328878d793cefd351a02093dd0c1e096d20f9231))


### 🧪 Tests 🧪

* deterministic accelerator stop/overlap tests (fixes flaky main CI) ([#24](https://github.com/AtomiCloud/nitrite.zinc/issues/24)) ([81030bd](https://github.com/AtomiCloud/nitrite.zinc/commit/81030bd8fd650a155176437cd6ce982a948d62e3))
* **payments:** pass auth helper to PaymentController after rebase on flags ([444abea](https://github.com/AtomiCloud/nitrite.zinc/commit/444abea09ccaf1c5f30f243696546fb449391b2c))

## [1.75.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.1...v1.75.2) (2026-12-13)


### 🐛 Bug Fixes 🐛

* **booking:** reject purchases for trains that do not run ([#80](https://github.com/AtomiCloud/nitroso.zinc/issues/80)) ([7082ac5](https://github.com/AtomiCloud/nitroso.zinc/commit/7082ac571e600acf105f9771c141ae141465f6b5))

## [1.75.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.0...v1.75.1) (2026-12-13)


### 🐛 Bug Fixes 🐛

* **storage:** upload ticket files with their known size ([#79](https://github.com/AtomiCloud/nitroso.zinc/issues/79)) ([7dc65aa](https://github.com/AtomiCloud/nitroso.zinc/commit/7dc65aa5c642f4abdc1fa6bd00e828d904cc7669))

## [1.75.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.74.1...v1.75.0) (2026-12-01)


### ✨ Features ✨

* **users:** let users turn off booking emails ([#78](https://github.com/AtomiCloud/nitroso.zinc/issues/78)) ([3834742](https://github.com/AtomiCloud/nitroso.zinc/commit/3834742b29c23560920b66e9b54b180f4a106f17))

## [1.74.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.74.0...v1.74.1) (2026-11-13)


### 🐛 Bug Fixes 🐛

* **withdrawals:** stop parking card refunds that are healthily in flight ([#77](https://github.com/AtomiCloud/nitroso.zinc/issues/77)) ([06fe119](https://github.com/AtomiCloud/nitroso.zinc/commit/06fe119e7750c2e7322558f2e223d653fa960011))

## [1.74.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.73.0...v1.74.0) (2026-10-31)


### ✨ Features ✨

* **booking:** 2h duplicate-passport window and KTMB account check ([#75](https://github.com/AtomiCloud/nitroso.zinc/issues/75)) ([02ac814](https://github.com/AtomiCloud/nitroso.zinc/commit/02ac8140fbba6af9c116fa4da4ac5b4d7276fcd0))

## [1.73.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.72.1...v1.73.0) (2026-10-14)


### ✨ Features ✨

* **pnl:** charge monthly infrastructure on the terminal P&L ([#74](https://github.com/AtomiCloud/nitroso.zinc/issues/74)) ([345b0d7](https://github.com/AtomiCloud/nitroso.zinc/commit/345b0d72d8564202690bbb49142ed674eccec5da))

## [1.72.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.72.0...v1.72.1) (2026-10-14)


### 🐛 Bug Fixes 🐛

* **pnl:** add missing CompletedWithActual to terminated arm ([#73](https://github.com/AtomiCloud/nitroso.zinc/issues/73)) ([b67a3f4](https://github.com/AtomiCloud/nitroso.zinc/commit/b67a3f41a926c24fd1f1de70cc52a22b4c1f00fd)), closes [#65](https://github.com/AtomiCloud/nitroso.zinc/issues/65)

## [1.72.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.71.1...v1.72.0) (2026-10-10)


### ✨ Features ✨

* **invoices:** price closed months at the measured ktmb fare ([#72](https://github.com/AtomiCloud/nitroso.zinc/issues/72)) ([2b5c8b0](https://github.com/AtomiCloud/nitroso.zinc/commit/2b5c8b068c9311c08f3dc2bbbb6749ab0570c417))

## [1.71.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.71.0...v1.71.1) (2026-10-10)


### 🐛 Bug Fixes 🐛

* **booking:** read complete ktmbAmount/ktmbCurrency from the form ([#71](https://github.com/AtomiCloud/nitroso.zinc/issues/71)) ([c504c9e](https://github.com/AtomiCloud/nitroso.zinc/commit/c504c9e94d3847b6927dd214f147a3dcc9e5580f))

## [1.71.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.70.1...v1.71.0) (2026-10-10)


### ✨ Features ✨

* **invoices:** price each invoice month at that month's ktmb fare ([#70](https://github.com/AtomiCloud/nitroso.zinc/issues/70)) ([3aa31cd](https://github.com/AtomiCloud/nitroso.zinc/commit/3aa31cd3a21dadbec1a7366a43dd3618da42cb1b))

## [1.70.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.70.0...v1.70.1) (2026-10-09)


### 🐛 Bug Fixes 🐛

* **airwallex:** accept colon-less UTC offsets in Airwallex timestamps ([#69](https://github.com/AtomiCloud/nitroso.zinc/issues/69)) ([ea4d1ce](https://github.com/AtomiCloud/nitroso.zinc/commit/ea4d1ce411c33ab06c86fad8c5b0670673f8b5e1))

## [1.70.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.69.1...v1.70.0) (2026-10-09)


### ✨ Features ✨

* **withdrawals:** let an admin complete a parked withdrawal by hand ([#68](https://github.com/AtomiCloud/nitroso.zinc/issues/68)) ([84db67f](https://github.com/AtomiCloud/nitroso.zinc/commit/84db67f0dc2c98a8a1b2baf24c0220dc496093b2))

## [1.69.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.69.0...v1.69.1) (2026-10-09)


### 🐛 Bug Fixes 🐛

* **withdrawals:** plan card refunds against airwallex's refund record ([#67](https://github.com/AtomiCloud/nitroso.zinc/issues/67)) ([6830385](https://github.com/AtomiCloud/nitroso.zinc/commit/68303858c21f33e1de2bb5c09ddf7269a98173aa))

## [1.69.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.68.1...v1.69.0) (2026-09-24)


### ✨ Features ✨

* **invoices:** generate partner invoices on demand ([#66](https://github.com/AtomiCloud/nitroso.zinc/issues/66)) ([f021b9f](https://github.com/AtomiCloud/nitroso.zinc/commit/f021b9f6cb301ce2dabba1fd573bd956462de6ce))

## [1.68.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.68.0...v1.68.1) (2026-09-08)


### 🐛 Bug Fixes 🐛

* **pnl:** expose KTMB cost coverage so uncosted months are detectable ([#65](https://github.com/AtomiCloud/nitroso.zinc/issues/65)) ([fe940ef](https://github.com/AtomiCloud/nitroso.zinc/commit/fe940efe44a77a227da69490d603d324e959b912))

## [1.68.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.67.1...v1.68.0) (2026-09-08)


### ✨ Features ✨

* **withdrawals:** reconcile historic paynow card refunds ([#64](https://github.com/AtomiCloud/nitroso.zinc/issues/64)) ([910f003](https://github.com/AtomiCloud/nitroso.zinc/commit/910f0035fa749d6bcadc81252474e1a825896f28))

## [1.67.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.67.0...v1.67.1) (2026-08-05)


### 🐛 Bug Fixes 🐛

* remove argocd sync hook from api deployment ([#63](https://github.com/AtomiCloud/nitroso.zinc/issues/63)) ([3db2012](https://github.com/AtomiCloud/nitroso.zinc/commit/3db2012b694f31b2033ab0d08fd64dc34d6064d9))

## [1.67.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.66.1...v1.67.0) (2026-08-04)


### ✨ Features ✨

* **withdrawals:** export refund ARNs in the tax csv ([#62](https://github.com/AtomiCloud/nitroso.zinc/issues/62)) ([f71578d](https://github.com/AtomiCloud/nitroso.zinc/commit/f71578d3cf0b7bb59496c24bd784c1d1967259cc))

## [1.66.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.66.0...v1.66.1) (2026-07-28)


### ⚠ BREAKING CHANGES

* **withdrawals:** Administrators without the owner role can no longer access GET /api/v1.0/Withdrawal/export.

* fix(withdrawals): keep the OnlyAdmin policy under the export owner guard

Review finding: dropping the export to bare [Authorize] let every authenticated
principal — ordinary customer JWTs and tin's M2M token included — into the
action body, leaving the single in-method owner guard as the only thing between
them and the full ledger. A refactor that dropped or reordered that line would
fail open with no middleware backstop.

Restores the house pattern used by the other owner-gated endpoints
(UserController Partners and PartnerPnl): the OnlyAdmin policy narrows entry to
admins, and GuardRoleIgnoreCaseAsync(Owner) narrows that to owners. Owner is an
additional grant on top of admin, so this excludes nobody who should have it.

The test harness builds its own service collection, and the real OnlyAdmin
policy comes from configuration, so it now declares an equivalent policy or the
middleware throws before evaluating the endpoint. The authenticated fixture also
carries admin alongside the mixed-case owner claim, matching how the roles
actually arrive.

### 🐛 Bug Fixes 🐛

* **withdrawals:** restrict export to owners ([#61](https://github.com/AtomiCloud/nitroso.zinc/issues/61)) ([bfe9958](https://github.com/AtomiCloud/nitroso.zinc/commit/bfe9958419fdc053488d79ea31e49c6ff2171ce8))

## [1.66.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.65.1...v1.66.0) (2026-07-28)


### ✨ Features ✨

* **withdrawals:** export tax evidence csv ([#60](https://github.com/AtomiCloud/nitroso.zinc/issues/60)) ([f86c923](https://github.com/AtomiCloud/nitroso.zinc/commit/f86c92369e8db2ef1168162654536b14305dc495))

## [1.65.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.65.0...v1.65.1) (2026-07-22)


### 🐛 Bug Fixes 🐛

* **payments:** tolerate repeated statuses when mapping history to dictionary ([#59](https://github.com/AtomiCloud/nitroso.zinc/issues/59)) ([0958c9d](https://github.com/AtomiCloud/nitroso.zinc/commit/0958c9db5af85f5a20462cbbf9cfd3de1e1c76b6))

## [1.65.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.2...v1.65.0) (2026-07-19)


### ✨ Features ✨

* trim passenger name and passport on write and clean existing rows ([#58](https://github.com/AtomiCloud/nitroso.zinc/issues/58)) ([adac1bf](https://github.com/AtomiCloud/nitroso.zinc/commit/adac1bfdbe1ddc10e135a32133e8bac7885a0429))

## [1.64.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.1...v1.64.2) (2026-07-15)


### 🐛 Bug Fixes 🐛

* partner consumption counting, reselling signal, owner-only access ([#57](https://github.com/AtomiCloud/nitroso.zinc/issues/57)) ([4ddddeb](https://github.com/AtomiCloud/nitroso.zinc/commit/4ddddebc52b447a6375b15edf300a92b7e40018e))

## [1.64.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.0...v1.64.1) (2026-07-15)


### 🐛 Bug Fixes 🐛

* saturate unrepresentable SGT range bounds in P&L queries ([#56](https://github.com/AtomiCloud/nitroso.zinc/issues/56)) ([94a83b2](https://github.com/AtomiCloud/nitroso.zinc/commit/94a83b2a976a3db5538ff98f9571f36d45faa855))

## [1.64.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.63.0...v1.64.0) (2026-07-15)


### ✨ Features ✨

* PDPA account wipe — erase PII, retain financial records ([#55](https://github.com/AtomiCloud/nitroso.zinc/issues/55)) ([745b050](https://github.com/AtomiCloud/nitroso.zinc/commit/745b050797404098adc1962dcd8cb508479dfbf8))

## [1.63.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.62.0...v1.63.0) (2026-07-15)


### ✨ Features ✨

* partner boost counts, account-fee capture, owner-gated history ([#54](https://github.com/AtomiCloud/nitroso.zinc/issues/54)) ([946da67](https://github.com/AtomiCloud/nitroso.zinc/commit/946da679cfe3021ee6ac0ce61d65f5d5c89e7799))

## [1.62.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.61.1...v1.62.0) (2026-07-15)


### ✨ Features ✨

* terminal-event P&L engine ([#53](https://github.com/AtomiCloud/nitroso.zinc/issues/53)) ([e474d3e](https://github.com/AtomiCloud/nitroso.zinc/commit/e474d3e3b6f77f155c051c88531b7dff0472935b))

## [1.61.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.61.0...v1.61.1) (2026-07-15)


### 🐛 Bug Fixes 🐛

* allow recording KTMB actual cost on terminated bookings ([#52](https://github.com/AtomiCloud/nitroso.zinc/issues/52)) ([50d8966](https://github.com/AtomiCloud/nitroso.zinc/commit/50d8966955da62f7fd3f80c79936c72ed00b94a5))

## [1.61.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.60.0...v1.61.0) (2026-07-15)


### ✨ Features ✨

* capture KTMB termination refunds ([#51](https://github.com/AtomiCloud/nitroso.zinc/issues/51)) ([0644cf9](https://github.com/AtomiCloud/nitroso.zinc/commit/0644cf969e3a849dbefc88dc31740b8e906b31a9)), closes [nitroso.tin#46](https://github.com/AtomiCloud/nitroso.tin/issues/46)

## [1.60.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.59.1...v1.60.0) (2026-07-15)


### ✨ Features ✨

* partner listing + per-user P&L ([#50](https://github.com/AtomiCloud/nitroso.zinc/issues/50)) ([614acf8](https://github.com/AtomiCloud/nitroso.zinc/commit/614acf886b490704f6eaf1486b233e45b5439143))

## [1.59.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.59.0...v1.59.1) (2026-07-14)


### 🐛 Bug Fixes 🐛

* sync payment gateway fees by attempt id + hourly auto-sync ([#49](https://github.com/AtomiCloud/nitroso.zinc/issues/49)) ([fe6b340](https://github.com/AtomiCloud/nitroso.zinc/commit/fe6b340f65640816906a02088a3a73400cb1e6da))

## [1.59.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.58.0...v1.59.0) (2026-07-14)


### ✨ Features ✨

* monthly P&L analysis endpoint ([#48](https://github.com/AtomiCloud/nitroso.zinc/issues/48)) ([bc8cf39](https://github.com/AtomiCloud/nitroso.zinc/commit/bc8cf39151f08bb4412a7277e48f06b5ab5239bd))

## [1.58.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.57.0...v1.58.0) (2026-07-14)


### ✨ Features ✨

* per-travel-day 6h-block profit analysis ([#47](https://github.com/AtomiCloud/nitroso.zinc/issues/47)) ([683384c](https://github.com/AtomiCloud/nitroso.zinc/commit/683384c8700107d50a81f9481e97c648a579750d))

## [1.57.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.56.0...v1.57.0) (2026-07-14)


### ✨ Features ✨

* **booking:** travel-date quarter-day demand analysis ([#46](https://github.com/AtomiCloud/nitroso.zinc/issues/46)) ([5caad60](https://github.com/AtomiCloud/nitroso.zinc/commit/5caad60a5d1c9843649bca378529109a7033cf6d))

## [1.56.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.55.1...v1.56.0) (2026-07-14)


### ✨ Features ✨

* **booking:** actual KTMB cost capture, backfill and MYR-SGD fx rates ([#45](https://github.com/AtomiCloud/nitroso.zinc/issues/45)) ([fa1020b](https://github.com/AtomiCloud/nitroso.zinc/commit/fa1020bf6115951e23d46e30a30c7faed64dc124))

## [1.55.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.55.0...v1.55.1) (2026-07-14)


### 🐛 Bug Fixes 🐛

* **booking:** slot-aware priority eligibility for the purchase page ([#44](https://github.com/AtomiCloud/nitroso.zinc/issues/44)) ([26ea1a3](https://github.com/AtomiCloud/nitroso.zinc/commit/26ea1a3f463a8e1375033cd976c59fc2b959941a))

## [1.55.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.54.0...v1.55.0) (2026-07-13)


### ✨ Features ✨

* **booking:** unify priority queue into one policy chain ([#43](https://github.com/AtomiCloud/nitroso.zinc/issues/43)) ([e1311aa](https://github.com/AtomiCloud/nitroso.zinc/commit/e1311aabd937e75359b15b8ec971428998629466))

## [1.54.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.53.0...v1.54.0) (2026-07-13)


### ✨ Features ✨

* **booking:** priority policies and per-timeslot slot cap ([#42](https://github.com/AtomiCloud/nitroso.zinc/issues/42)) ([ad91adc](https://github.com/AtomiCloud/nitroso.zinc/commit/ad91adc269b5d6e5c51df9146e180ae76602ab91))

## [1.53.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.52.0...v1.53.0) (2026-07-13)


### ✨ Features ✨

* **booking:** expose priority/normal split in queue position ([#41](https://github.com/AtomiCloud/nitroso.zinc/issues/41)) ([4f0f3f3](https://github.com/AtomiCloud/nitroso.zinc/commit/4f0f3f365e2c750da589861ac671ea84ca542bc4))

## [1.52.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.51.0...v1.52.0) (2026-07-13)


### ✨ Features ✨

* **booking:** order priority group by boost time ([#40](https://github.com/AtomiCloud/nitroso.zinc/issues/40)) ([21d5a69](https://github.com/AtomiCloud/nitroso.zinc/commit/21d5a69db9c3aa7f6f98f3754c2ae8fa4e0f34d7))

## [1.51.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.50.0...v1.51.0) (2026-07-12)


### ✨ Features ✨

* **analysis:** airwallex fee capture, ktmb costs, priority queue split ([#39](https://github.com/AtomiCloud/nitroso.zinc/issues/39)) ([71736b8](https://github.com/AtomiCloud/nitroso.zinc/commit/71736b83617260be2bc235f8cf1015759578ea73))

## [1.50.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.49.0...v1.50.0) (2026-07-12)


### ✨ Features ✨

* **withdrawal:** configurable method policy and sweep switch ([#38](https://github.com/AtomiCloud/nitroso.zinc/issues/38)) ([9a73871](https://github.com/AtomiCloud/nitroso.zinc/commit/9a73871fcafd0a5440260b397912928afa564b6a))

## [1.49.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.48.0...v1.49.0) (2026-07-12)


### ✨ Features ✨

* **analysis:** sales analysis endpoints and priority boost targeting ([#37](https://github.com/AtomiCloud/nitroso.zinc/issues/37)) ([f72d779](https://github.com/AtomiCloud/nitroso.zinc/commit/f72d779ee353970d5b227d67d706dc74ce583967))

## [1.48.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.47.0...v1.48.0) (2026-07-11)


### ✨ Features ✨

* **withdrawal:** card-refund rail with fragmented oldest-first refunds ([#36](https://github.com/AtomiCloud/nitroso.zinc/issues/36)) ([4fdce5e](https://github.com/AtomiCloud/nitroso.zinc/commit/4fdce5e62328b8daa2cf38c27a5ecd1bb749e843))

## [1.47.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.2...v1.47.0) (2026-07-10)


### ✨ Features ✨

* **booking:** recovery retries and ticket repair ([#35](https://github.com/AtomiCloud/nitroso.zinc/issues/35)) ([44a86f5](https://github.com/AtomiCloud/nitroso.zinc/commit/44a86f5456831d658e8b76d6f7d131bce3278d2d))

## [1.46.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.1...v1.46.2) (2026-07-10)


### 🐛 Bug Fixes 🐛

* **booking:** enforce Singapore cutoff and harden stats ([#34](https://github.com/AtomiCloud/nitroso.zinc/issues/34)) ([0b8cf2d](https://github.com/AtomiCloud/nitroso.zinc/commit/0b8cf2da3d992aab1db444ea4d977101d5fb675f))

## [1.46.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.0...v1.46.1) (2026-07-10)


### 🐛 Bug Fixes 🐛

* **pricing:** correct lead-time targeting ([#33](https://github.com/AtomiCloud/nitroso.zinc/issues/33)) ([c65cf39](https://github.com/AtomiCloud/nitroso.zinc/commit/c65cf39494aad4695ec2bb9ad8452d0924d58faf))

## [1.46.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.45.0...v1.46.0) (2026-07-10)


### ✨ Features ✨

* **stats:** stats v2 via materialized view, new dims, milestones ([#32](https://github.com/AtomiCloud/nitroso.zinc/issues/32)) ([eff52f5](https://github.com/AtomiCloud/nitroso.zinc/commit/eff52f5be9cbe3a0868130db158206ae5e29d90e))

## [1.45.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.44.0...v1.45.0) (2026-07-09)


### ✨ Features ✨

* **pricing:** per-slot pricing, discount targeting, extra roles, termination fee ([#31](https://github.com/AtomiCloud/nitroso.zinc/issues/31)) ([31e859e](https://github.com/AtomiCloud/nitroso.zinc/commit/31e859e3cd37d22969a84c3bc85c67bd2b624a0c))

## [1.44.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.43.1...v1.44.0) (2026-07-09)


### ✨ Features ✨

* **cost:** policy engine and priority queue ([#30](https://github.com/AtomiCloud/nitroso.zinc/issues/30)) ([794860f](https://github.com/AtomiCloud/nitroso.zinc/commit/794860fd130613bdfa90015061cb7eeed7b94acc))

## [1.43.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.43.0...v1.43.1) (2026-07-09)


### 🐛 Bug Fixes 🐛

* **storage:** verify object persisted after upload before returning its key ([#28](https://github.com/AtomiCloud/nitroso.zinc/issues/28)) ([520b2df](https://github.com/AtomiCloud/nitroso.zinc/commit/520b2dfb97198d921194e112f7bc16fec3ecc800))

## [1.43.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.42.0...v1.43.0) (2026-07-09)


### ✨ Features ✨

* **bookings:** queue position, search totals, stats, fuzzy name, SGT emails ([#29](https://github.com/AtomiCloud/nitroso.zinc/issues/29)) ([3e382ab](https://github.com/AtomiCloud/nitroso.zinc/commit/3e382ab363096bbdbe5f1f4805f160b324bdbea7))

## [1.42.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.41.0...v1.42.0) (2026-07-09)


### ✨ Features ✨

* **fees:** fee queue with flat+percentage for withdrawal and deposit ([#27](https://github.com/AtomiCloud/nitroso.zinc/issues/27)) ([f1312c3](https://github.com/AtomiCloud/nitroso.zinc/commit/f1312c32650becb846700860dcc96033a6900b2b))

## [1.41.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.40.0...v1.41.0) (2026-07-09)


### ✨ Features ✨

* **withdrawal:** admin-editable fee rate stored in the database ([39cfc42](https://github.com/AtomiCloud/nitroso.zinc/commit/39cfc428c9a586078476360b017a07273fe16c17))
* **withdrawal:** schedulable fee changes via effective date ([8bc73e5](https://github.com/AtomiCloud/nitroso.zinc/commit/8bc73e530cb581348df37e78b2be7196435f30b5))


### 🐛 Bug Fixes 🐛

* **withdrawal:** no zero-fee ledger row, reject past effective dates ([1a2b0f2](https://github.com/AtomiCloud/nitroso.zinc/commit/1a2b0f23a46951f184d94c93ed1222ab3703886d))

## [1.40.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.39.0...v1.40.0) (2026-07-08)


### ✨ Features ✨

* **passenger:** expose owner user id on passenger responses ([90eacd0](https://github.com/AtomiCloud/nitroso.zinc/commit/90eacd09d12b7d71b92bea65bc124e8c383c2085))
* **booking:** sort by purchase and fulfilment instants ([90a57fb](https://github.com/AtomiCloud/nitroso.zinc/commit/90a57fbfa653561b4800ac0b07fb02a09c27b3e2))

## [1.39.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.38.0...v1.39.0) (2026-07-08)


### ✨ Features ✨

* **withdrawal:** gateway reconciliation and RequireManualIntervention ([8ec0032](https://github.com/AtomiCloud/nitroso.zinc/commit/8ec003259bbb38fa76d96702a2c5e26593bb6f85))

## [1.38.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.37.0...v1.38.0) (2026-07-08)


### ✨ Features ✨

* **withdrawal:** 4 percent fee and automated Airwallex PayNow payout ([dcd6be5](https://github.com/AtomiCloud/nitroso.zinc/commit/dcd6be56f2dd33103c085bf9be9ed4ecf7332b31))
* **booking:** expose owner user id on booking responses ([b6a161c](https://github.com/AtomiCloud/nitroso.zinc/commit/b6a161ce624cf203ec1201c30afe39b5f878129d))
* **booking:** stamp LastBuyingAt and guard revert with force flag ([8ae4d3e](https://github.com/AtomiCloud/nitroso.zinc/commit/8ae4d3e2c541974d2d20ba00f43b28e25f291407))
* **announcement:** withdrawal fee email with admin endpoints ([cb5cfd0](https://github.com/AtomiCloud/nitroso.zinc/commit/cb5cfd0d5e8cd42721d41e33422d135fca68e381))


### 🐛 Bug Fixes 🐛

* **withdrawal:** guard phase 3 against concurrent transitions ([5539868](https://github.com/AtomiCloud/nitroso.zinc/commit/5539868ecb51d724fec899d9fe8ff171b0f89d09))
* **withdrawal:** map operation errors to 4xx, add escape hatches ([e90c5c8](https://github.com/AtomiCloud/nitroso.zinc/commit/e90c5c80d578f4c581a9e538c55e46a7aa3b8b44))
* **withdrawal:** no double payout on ambiguous gateway failure ([8103fd0](https://github.com/AtomiCloud/nitroso.zinc/commit/8103fd00b1c45102c16756ce0d8f17b89f95ad3b))
* **withdrawal:** review feedback on audit trail, PII and validation ([2c3b4b0](https://github.com/AtomiCloud/nitroso.zinc/commit/2c3b4b0ac6625ba2fa93bbc43e1de0d18f4a3c57))
* **booking:** stable pagination order and dead-constant cleanup ([3a50cf6](https://github.com/AtomiCloud/nitroso.zinc/commit/3a50cf62f4287d7f439d5fec621584f7cfc4fdc7))

## [1.37.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.36.0...v1.37.0) (2026-07-05)


### ✨ Features ✨

* **booking:** admin resolution actions for RequireManualIntervention ([602b48d](https://github.com/AtomiCloud/nitroso.zinc/commit/602b48dfa41dc317a2941dbc62393258d601e7e4))

## [1.36.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.35.0...v1.36.0) (2026-07-05)


### ✨ Features ✨

* **booking:** atomic Buying->Pending revert + allow tin to GET booking ([d7de5f5](https://github.com/AtomiCloud/nitroso.zinc/commit/d7de5f59daf97cc754ac050e999c86350e6d2ebc))

## [1.35.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.34.0...v1.35.0) (2026-07-04)


### ✨ Features ✨

* **booking:** dedicated Duplicate + ManualIntervention customer emails ([ce6db5b](https://github.com/AtomiCloud/nitroso.zinc/commit/ce6db5bd613bb5cdfdb91d2408a472f5201bdfa8))

## [1.34.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.2...v1.34.0) (2026-07-03)


### ✨ Features ✨

* **booking:** duplicate-passport recovery states, remove unguarded revert ([3dc03f3](https://github.com/AtomiCloud/nitroso.zinc/commit/3dc03f3a620fd7bf38c6bbb58afd5008a96be307))


### 🐛 Bug Fixes 🐛

* **booking:** guard Complete and Duplicate against double money moves ([e09c936](https://github.com/AtomiCloud/nitroso.zinc/commit/e09c936a1c86b8c4e2893999cdec6213f396ee48))
* **booking:** guard the Buying transition against stale status writes ([751e543](https://github.com/AtomiCloud/nitroso.zinc/commit/751e543a9116506de954c90c8f5f1b862e67b100))
* **booking:** run status-only recovery transitions inside a transaction ([be01103](https://github.com/AtomiCloud/nitroso.zinc/commit/be01103ea8f4b4e14e9a0938e9729466dfab1b1c))

## [1.33.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.1...v1.33.2) (2025-10-05)


### 🐛 Bug Fixes 🐛

* bitnami legacy problem ([4d1baad](https://github.com/AtomiCloud/nitroso.zinc/commit/4d1baad0fbf3c4f6eb4d2ee300c1703c47030e2d))
* ci ([4025300](https://github.com/AtomiCloud/nitroso.zinc/commit/4025300ac3fd7f9b588662033cdc88be402d3ce9))
* missing nix setup ([85f72a9](https://github.com/AtomiCloud/nitroso.zinc/commit/85f72a9af98f40f8b55742653c55f8924867242a))

## [1.33.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.0...v1.33.1) (2025-08-22)


### 🐛 Bug Fixes 🐛

* incorrect booking links ([9e10d51](https://github.com/AtomiCloud/nitroso.zinc/commit/9e10d51ca2a6069823a9c3d02cc04084749b4676))

## [1.33.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.32.1...v1.33.0) (2025-08-17)


### ✨ Features ✨

* reduce the timeout to 5 seconds ([b47ece8](https://github.com/AtomiCloud/nitroso.zinc/commit/b47ece85958d7952294a997b7e8a2bd8e8df4a7d))

## [1.32.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.32.0...v1.32.1) (2025-08-17)


### 🐛 Bug Fixes 🐛

* use SES to send out emails ([32ddfff](https://github.com/AtomiCloud/nitroso.zinc/commit/32ddfffd8de229b320d4c869a34d71e56d20e7bd))

## [1.32.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.31.0...v1.32.0) (2025-08-17)


### ✨ Features ✨

* log smtp config on failure ([f284134](https://github.com/AtomiCloud/nitroso.zinc/commit/f284134eaeefda8325833a1a2aeb4a8f8cd1bb44))

## [1.31.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.30.1...v1.31.0) (2025-08-17)


### ✨ Features ✨

* missing exception in logs ([7c0acba](https://github.com/AtomiCloud/nitroso.zinc/commit/7c0acbaf87f1b155266564c955830877ef4d429a))

## [1.30.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.30.0...v1.30.1) (2025-08-17)


### 🐛 Bug Fixes 🐛

* incorrect production value ([23fd8c9](https://github.com/AtomiCloud/nitroso.zinc/commit/23fd8c931eaf3c2360a059e05130a66c587c5ca5))

## [1.30.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.29.0...v1.30.0) (2025-08-10)


### 📜 Documentation 📜

* smtpclientfactory ambiguity ([3990fab](https://github.com/AtomiCloud/nitroso.zinc/commit/3990fab14a821474dfdb2a886521830114b484f3))


### ✨ Features ✨

* allow events to send email ([8a1d0e0](https://github.com/AtomiCloud/nitroso.zinc/commit/8a1d0e05090d8dfe62c83f2defbb99638d06cc09))
* thread-safe cache ([c2cbdae](https://github.com/AtomiCloud/nitroso.zinc/commit/c2cbdae7644f02704527477b13e2c37020109ff4))


### 🐛 Bug Fixes 🐛

* add cancellation tokent to smtp client ([cb4eba3](https://github.com/AtomiCloud/nitroso.zinc/commit/cb4eba370e91e4fe76f73af1161bf7ef118b7b92))
* className placed inside style object – invalid JSX ([4806e09](https://github.com/AtomiCloud/nitroso.zinc/commit/4806e09601b3923cbba50d94670b78a5954fe9e5))
* incorrect baseUrl injection ([94d6a3d](https://github.com/AtomiCloud/nitroso.zinc/commit/94d6a3db56e43ac77fad6ba4cc25e05ad4218e0c))
* strip trailing slashes for pichu & pikachu baseUrl ([18204d4](https://github.com/AtomiCloud/nitroso.zinc/commit/18204d4f46a7b7dbea1fd9203cd453fc6feca026))

## [1.29.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.4...v1.29.0) (2025-08-03)


### ✨ Features ✨

* sync email, email verified, roles ([bea47ef](https://github.com/AtomiCloud/nitroso.zinc/commit/bea47efa4ce6118d889fd3f09d5212ef9768af42))


### 🐛 Bug Fixes 🐛

* incorrect release pins ([df81a32](https://github.com/AtomiCloud/nitroso.zinc/commit/df81a32826fb0c9b901956548773396aaa4b0813))
* prettier formatting ([be77dbb](https://github.com/AtomiCloud/nitroso.zinc/commit/be77dbb9cac1257d0266ec9e040134fcccf68296))

## [1.28.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.3...v1.28.4) (2024-08-12)


### 🐛 Bug Fixes 🐛

* move termination to use stream redis ([3dcdea8](https://github.com/AtomiCloud/nitroso.zinc/commit/3dcdea8be2e7ac4b4b791c1117e524deabd902b7))

## [1.28.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.2...v1.28.3) (2024-08-11)


### 🐛 Bug Fixes 🐛

* incorrect client ID in nitroso ([db90b8f](https://github.com/AtomiCloud/nitroso.zinc/commit/db90b8f836da0d8ff3d02e3bf8ccd1c9ef5c8b41))

## [1.28.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.1...v1.28.2) (2024-08-11)


### 🐛 Bug Fixes 🐛

* **revert:** non-all search ([bf2d7eb](https://github.com/AtomiCloud/nitroso.zinc/commit/bf2d7eb5b4adc53656f1aa0fdc9f361be2e20133))

## [1.28.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.0...v1.28.1) (2024-08-11)


### 🐛 Bug Fixes 🐛

* use manual key references ([551aabc](https://github.com/AtomiCloud/nitroso.zinc/commit/551aabcf66a0cb4dc37d4147f4499ba7e6f2032a))

## [1.28.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.27.0...v1.28.0) (2024-08-11)


### ✨ Features ✨

* migrate to infisical ([048b5b4](https://github.com/AtomiCloud/nitroso.zinc/commit/048b5b4a2ce81830e9dee95b37b1918e6e9e4459))


### 🐛 Bug Fixes 🐛

* configuration and helm lock ([9b289fa](https://github.com/AtomiCloud/nitroso.zinc/commit/9b289faaa6dbf92dd3f6af92a0466ba9fda70d08))
* merge ([562e21b](https://github.com/AtomiCloud/nitroso.zinc/commit/562e21b846cf9e1e20bb77cbe963c24659396b17))

## [1.27.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.26.0...v1.27.0) (2024-07-13)


### ✨ Features ✨

* disable CDC to capture buying state ([dc203bd](https://github.com/AtomiCloud/nitroso.zinc/commit/dc203bd6fb723e8687378319c5bd81272d975cc4))

## [1.26.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.4...v1.26.0) (2024-07-13)


### ✨ Features ✨

* allow tin to receive to search ([3b77a5d](https://github.com/AtomiCloud/nitroso.zinc/commit/3b77a5d0d439963ee8b638e0f5b6a7587b1d5f26))

## [1.25.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.3...v1.25.4) (2024-07-13)


### 🐛 Bug Fixes 🐛

* migrate back to local redis ([2868cab](https://github.com/AtomiCloud/nitroso.zinc/commit/2868cab610d5075afd54fe1fd0e5da9e050b0811))

## [1.25.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.2...v1.25.3) (2024-07-13)


### 🐛 Bug Fixes 🐛

* missing validators in passenger and bookings ([c2f83d2](https://github.com/AtomiCloud/nitroso.zinc/commit/c2f83d219c4337e5bd15b8765610101903eda926))

## [1.25.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.1...v1.25.2) (2024-07-13)


### 🐛 Bug Fixes 🐛

* bump ([10230ad](https://github.com/AtomiCloud/nitroso.zinc/commit/10230addd231ee76125eec0667993b315287115e))

## [1.25.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.0...v1.25.1) (2024-07-13)


### 🐛 Bug Fixes 🐛

* incorrect regex validation for passenger for fullname ([e98723c](https://github.com/AtomiCloud/nitroso.zinc/commit/e98723cbdc9e086e8204f4a037fd7848813bb97c))

## [1.25.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.24.0...v1.25.0) (2024-07-13)


### ✨ Features ✨

* revert buying status ([dd63aee](https://github.com/AtomiCloud/nitroso.zinc/commit/dd63aeeaad017114b3eee286e20b3becd4c4f203))


### 🐛 Bug Fixes 🐛

* incorrect validation for passport ([3081ce7](https://github.com/AtomiCloud/nitroso.zinc/commit/3081ce74ee4fc5bad8ac32d7ebc6ab04fa367507))


### 🔼 Dependency Upstreams 🔼

* update sg to 0.9.0 ([1d3b8ce](https://github.com/AtomiCloud/nitroso.zinc/commit/1d3b8ce5545cf5c7be7fef45ed08d2510b2d34b4))

## [1.24.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.23.0...v1.24.0) (2024-03-07)


### ✨ Features ✨

* configuration termination timing ([4b3c258](https://github.com/AtomiCloud/nitroso.zinc/commit/4b3c258003dedb333e57775fc0d8e8397a55a1db))

## [1.23.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.3...v1.23.0) (2024-03-07)


### ✨ Features ✨

* look forward 2 hours to check which tickets should be refunded ([61050d9](https://github.com/AtomiCloud/nitroso.zinc/commit/61050d9da75d4f8221ba188ed986ff142794b945))

## [1.22.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.2...v1.22.3) (2024-03-05)


### 🐛 Bug Fixes 🐛

* passenger name validation incorrect ([2e12d86](https://github.com/AtomiCloud/nitroso.zinc/commit/2e12d86a82be489960bd1716447fb6803d1c2085))

## [1.22.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.1...v1.22.2) (2024-03-05)


### 🐛 Bug Fixes 🐛

* regex for passenger full name ([ef0c62b](https://github.com/AtomiCloud/nitroso.zinc/commit/ef0c62b449249e35e54e202125c365f177810b0e))

## [1.22.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.0...v1.22.1) (2024-03-02)


### 🐛 Bug Fixes 🐛

* remove nullable ([470576f](https://github.com/AtomiCloud/nitroso.zinc/commit/470576f2c0da8b176c1472dd5d493d6b8af5ef43))
* withdrawal cannot be rejected ([239ffc0](https://github.com/AtomiCloud/nitroso.zinc/commit/239ffc01ade95e576b463b2646f7891ba675b6f1))

## [1.22.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.3...v1.22.0) (2024-03-01)


### ✨ Features ✨

* order by latst date ([60505cd](https://github.com/AtomiCloud/nitroso.zinc/commit/60505cdf43fb14a1b30cecbf56f4e38cc697536f))

## [1.21.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.2...v1.21.3) (2024-03-01)


### 🐛 Bug Fixes 🐛

* delay transaction problem ([0bcbdbd](https://github.com/AtomiCloud/nitroso.zinc/commit/0bcbdbd2864e4463da0b688fd8548a741793920d))

## [1.21.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.1...v1.21.2) (2024-03-01)


### 🐛 Bug Fixes 🐛

* missing config for QueueName ([367ae40](https://github.com/AtomiCloud/nitroso.zinc/commit/367ae40bf1b1e48928ed47751c769b3462458ffe))

## [1.21.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.0...v1.21.1) (2024-03-01)


### 🐛 Bug Fixes 🐛

* transaciton error in callbacks ([03c08fd](https://github.com/AtomiCloud/nitroso.zinc/commit/03c08fd17a530dcfcc211e5a13b1ec69c8e02014))

## [1.21.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.2...v1.21.0) (2024-03-01)


### ✨ Features ✨

* write to to terminator queue when terminate ([5fee1fc](https://github.com/AtomiCloud/nitroso.zinc/commit/5fee1fc8239aefbd6d666b6d744104d922efbafe))

## [1.20.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.1...v1.20.2) (2024-03-01)


### 🐛 Bug Fixes 🐛

* incorrect payment update due to not updating wallet ([dca4011](https://github.com/AtomiCloud/nitroso.zinc/commit/dca40118d32824e93a50cc375780a8a715f75de1))

## [1.20.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.0...v1.20.1) (2024-03-01)


### 🐛 Bug Fixes 🐛

* prevent termination after 30min before tickets ([80958d9](https://github.com/AtomiCloud/nitroso.zinc/commit/80958d9e482d82f65c1ef9b4ebc24d8adc8dec37))

## [1.20.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.19.1...v1.20.0) (2024-03-01)


### ✨ Features ✨

* airwallex webhook acceptor ([2247635](https://github.com/AtomiCloud/nitroso.zinc/commit/2247635aab796e604aec870fd29d035c88a6e906))
* initial payment design ([d3c1143](https://github.com/AtomiCloud/nitroso.zinc/commit/d3c1143c1b78f9adff0f359e53cbc017588117c5))

## [1.19.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.19.0...v1.19.1) (2024-02-29)


### 🐛 Bug Fixes 🐛

* Scope under App.Error.V1 doesn't have parameterless constructors ([743fbb2](https://github.com/AtomiCloud/nitroso.zinc/commit/743fbb2c5748c183dadc66b87b1a03f9bb18e7da))

## [1.19.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.18.0...v1.19.0) (2024-02-28)


### ✨ Features ✨

* endpoint to list bookings to refund ([7a18866](https://github.com/AtomiCloud/nitroso.zinc/commit/7a1886678ab581534003259c5c6827c05e83cedf))

## [1.18.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.2...v1.18.0) (2024-02-28)


### ✨ Features ✨

* store booking number and ticket number ([1184bfd](https://github.com/AtomiCloud/nitroso.zinc/commit/1184bfd7eb8ae78d3da533da665cdc63e54ac0a7))

## [1.17.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.1...v1.17.2) (2024-02-25)


### 🐛 Bug Fixes 🐛

* allow release to not depend on helm publish ([aa6c3dc](https://github.com/AtomiCloud/nitroso.zinc/commit/aa6c3dcdc0f1143a0f85f6529d960e25dd289a77))

## [1.17.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.0...v1.17.1) (2024-02-25)


### 🐛 Bug Fixes 🐛

* test CI ([5cd0be6](https://github.com/AtomiCloud/nitroso.zinc/commit/5cd0be6cece2822bec54b4401018bca6f2c35c52))

## [1.17.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.16.0...v1.17.0) (2024-02-24)


### ✨ Features ✨

* migrate to new actions ([58db85c](https://github.com/AtomiCloud/nitroso.zinc/commit/58db85c548d689f42fbb19f434f50a3ddf066064))


### 🐛 Bug Fixes 🐛

* incorrect docker action ([e949cb6](https://github.com/AtomiCloud/nitroso.zinc/commit/e949cb6874e7ec0fdb85944870f515ea255a1187))
* incorrect docker action ([dc3d357](https://github.com/AtomiCloud/nitroso.zinc/commit/dc3d35749d9d5323853613c2a052e64a788b5d8e))
* missing github action branch in docker build step ([8383da2](https://github.com/AtomiCloud/nitroso.zinc/commit/8383da2dce7b250f599e1e639d067779416db035))

## [1.16.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.15.0...v1.16.0) (2024-01-25)


### ✨ Features ✨

* allowing update as admin ([2d72974](https://github.com/AtomiCloud/nitroso.zinc/commit/2d729743acd0e942287071acdb989cfd073aeffa))

## [1.15.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.3...v1.15.0) (2024-01-21)


### ✨ Features ✨

* allow frontend to query counts ([e1a30c0](https://github.com/AtomiCloud/nitroso.zinc/commit/e1a30c0f827c763416e9f9d2f4fe02e802097655))
* cost and discounts ([3b58f41](https://github.com/AtomiCloud/nitroso.zinc/commit/3b58f41e65fdd4d4cb61594690676c5c7cef7af4))

## [1.14.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.2...v1.14.3) (2024-01-18)


### 🐛 Bug Fixes 🐛

* required for non-nullable by default ([e835bc2](https://github.com/AtomiCloud/nitroso.zinc/commit/e835bc24007238b2c1977957aa36ae453eda1873))

## [1.14.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.1...v1.14.2) (2024-01-18)


### 🐛 Bug Fixes 🐛

* incorrect cancel withdrawal request transaction ([08dbce3](https://github.com/AtomiCloud/nitroso.zinc/commit/08dbce394dd61a1dc5e987bd88247bbf6f5f2dad))

## [1.14.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.0...v1.14.1) (2024-01-18)


### 🐛 Bug Fixes 🐛

* incorrect transaction type ([6ba0acc](https://github.com/AtomiCloud/nitroso.zinc/commit/6ba0acc368153efc19096e47b3f4cfa1951977be))
* order withdrawal ([98b308f](https://github.com/AtomiCloud/nitroso.zinc/commit/98b308f134448577b73b21ac763a3e54a7f4f400))
* transaction orderby createdAt ([5db7fed](https://github.com/AtomiCloud/nitroso.zinc/commit/5db7fed5a8e19e4d5378d19b3ff35925a2105f20))

## [1.14.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.13.0...v1.14.0) (2024-01-14)


### ✨ Features ✨

* provider user ID in wallet ([52abd9b](https://github.com/AtomiCloud/nitroso.zinc/commit/52abd9b5a0eb6bb39ec15d69bf280fd868f59caf))

## [1.13.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.12.1...v1.13.0) (2024-01-14)


### ✨ Features ✨

* allow admin to access wallet ([ac3b240](https://github.com/AtomiCloud/nitroso.zinc/commit/ac3b24008d106814ec79d5c20a1c59d0724cbab1))


### 🐛 Bug Fixes 🐛

* allow admins to access user table ([3aab6c9](https://github.com/AtomiCloud/nitroso.zinc/commit/3aab6c9a5d80bd93635ed0387c12eeb6b07f1628))

## [1.12.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.12.0...v1.12.1) (2024-01-13)


### 🐛 Bug Fixes 🐛

* better auth resp for policy ([604128d](https://github.com/AtomiCloud/nitroso.zinc/commit/604128d22a075bf99064a9fcf0f2760315f934c4))

## [1.12.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.11.0...v1.12.0) (2024-01-13)


### ✨ Features ✨

* improve auth error handling ([89c07ee](https://github.com/AtomiCloud/nitroso.zinc/commit/89c07eef96e69ed51fcac21cbde025156e914b5a))

## [1.11.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.10.0...v1.11.0) (2024-01-12)


### ✨ Features ✨

* withdrawal ([434c7f6](https://github.com/AtomiCloud/nitroso.zinc/commit/434c7f62f6a672d5e9254f90da9918efd8bd240e))

## [1.10.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.9.0...v1.10.0) (2024-01-07)


### ✨ Features ✨

* allow admin to topup wallet ([8cf8e66](https://github.com/AtomiCloud/nitroso.zinc/commit/8cf8e6630b2f214426a1afa966babb2517fa3d94))
* allow cost calcualtor to take in roles ([c12225d](https://github.com/AtomiCloud/nitroso.zinc/commit/c12225dbdfa78baf5d156469124050339f59f88d))

## [1.9.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.8...v1.9.0) (2024-01-07)


### ✨ Features ✨

* wallet and transaction API ([230f980](https://github.com/AtomiCloud/nitroso.zinc/commit/230f980b8c1c81e9c56126fa9d1d8ee82c664825))

## [1.8.8](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.7...v1.8.8) (2024-01-02)


### 🐛 Bug Fixes 🐛

* incorrect service name for master redis ([7c1f9ec](https://github.com/AtomiCloud/nitroso.zinc/commit/7c1f9ec99d5fdfa041827845b32cea28d142a89c))
* no update for helm lock ([fce40c5](https://github.com/AtomiCloud/nitroso.zinc/commit/fce40c5e4bd37124bf016119ba319c017b943881))
* use real redis for streams ([7eaf117](https://github.com/AtomiCloud/nitroso.zinc/commit/7eaf117c289fe5436eabbf52658e4cbf3b43e73e))

## [1.8.7](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.6...v1.8.7) (2023-12-27)


### 🐛 Bug Fixes 🐛

* change health check interval to 30s ([10fc265](https://github.com/AtomiCloud/nitroso.zinc/commit/10fc2651f60aea1b740a913c5399a3bb4b067198))

## [1.8.6](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.5...v1.8.6) (2023-12-27)


### 🐛 Bug Fixes 🐛

* missing sync hook ([33c4283](https://github.com/AtomiCloud/nitroso.zinc/commit/33c4283d903e91e03c638078b9fc354362757164))

## [1.8.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.4...v1.8.5) (2023-12-27)


### 🐛 Bug Fixes 🐛

* migration job not re-creating ([7f5773d](https://github.com/AtomiCloud/nitroso.zinc/commit/7f5773de563ebd67866c2eb57582f7deb55ac936))

## [1.8.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.3...v1.8.4) (2023-12-27)


### 🐛 Bug Fixes 🐛

* drop_log annotation to disable double logging ([9cb036f](https://github.com/AtomiCloud/nitroso.zinc/commit/9cb036f55a1b3a99b9e784e545b52de8c45fbd01))

## [1.8.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.2...v1.8.3) (2023-12-27)


### 🐛 Bug Fixes 🐛

* conflicting root secret name ([ae744f0](https://github.com/AtomiCloud/nitroso.zinc/commit/ae744f07fe144af7eba967973b96c4a8ca6cca3a))
* missing secret ([8f92ede](https://github.com/AtomiCloud/nitroso.zinc/commit/8f92ede6ccae0a3bcfe755563fbf2d7626cf6ae7))
* unpin tzdata and cacerts for alpine docker images ([35b0303](https://github.com/AtomiCloud/nitroso.zinc/commit/35b03035c8a41c3b2c7333ed4db506cd90c80668))

## [1.8.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.1...v1.8.2) (2023-12-21)


### 🐛 Bug Fixes 🐛

* incorrect descope config for pikachu and raichu ([4e52e44](https://github.com/AtomiCloud/nitroso.zinc/commit/4e52e449378e0a01900e5198f5d38ab8ede1d5e7))

## [1.8.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.0...v1.8.1) (2023-12-20)


### 🐛 Bug Fixes 🐛

* incorrect descope id ([a2e6c58](https://github.com/AtomiCloud/nitroso.zinc/commit/a2e6c585b5caf2383165594b530a4c5c982f219c))

## [1.8.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.7.0...v1.8.0) (2023-12-18)


### ✨ Features ✨

* allow for reserving ([d35424f](https://github.com/AtomiCloud/nitroso.zinc/commit/d35424f0c00f60dadc935f6b25a49f241b1acc1e))

## [1.7.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.5...v1.7.0) (2023-12-17)


### ✨ Features ✨

* single passenger per booking ([2ddf421](https://github.com/AtomiCloud/nitroso.zinc/commit/2ddf4216200271263f964bb1ed33f2cd7c508dea))
* tickets field ([f3e5ae7](https://github.com/AtomiCloud/nitroso.zinc/commit/f3e5ae7717634d6229c8286c5d4e7b81fbcf0e0c))

## [1.6.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.4...v1.6.5) (2023-12-13)


### 🐛 Bug Fixes 🐛

* missing direction for bookings ([0d9980f](https://github.com/AtomiCloud/nitroso.zinc/commit/0d9980f73d3991ca751ebf9b63e967fe9ee1cc16))

## [1.6.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.3...v1.6.4) (2023-12-12)


### 🐛 Bug Fixes 🐛

* auth with tin role ([c2b73d9](https://github.com/AtomiCloud/nitroso.zinc/commit/c2b73d923d2cb11c91564c517ecfef8a23085c09))

## [1.6.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.2...v1.6.3) (2023-12-12)


### 🐛 Bug Fixes 🐛

* missing tzdata in Docker container ([1554ed5](https://github.com/AtomiCloud/nitroso.zinc/commit/1554ed5603590c49cc21f7ba2d393fc914db79d6))

## [1.6.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.1...v1.6.2) (2023-12-12)


### 🐛 Bug Fixes 🐛

* incorrect Direction swagger ([11f2f86](https://github.com/AtomiCloud/nitroso.zinc/commit/11f2f8621bc8dc47e75897568377a69a522348c7))

## [1.6.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.0...v1.6.1) (2023-12-12)


### 🐛 Bug Fixes 🐛

* swagger parameter name match case from FromRoute attributes ([305676c](https://github.com/AtomiCloud/nitroso.zinc/commit/305676ca1666fc0f00dbb130a61eaa97899818ea))

## [1.6.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.5.0...v1.6.0) (2023-12-12)


### ✨ Features ✨

* configuration for CountSyncer ([1b19f04](https://github.com/AtomiCloud/nitroso.zinc/commit/1b19f04307ddd560ddb480def83d79e83144e82f))


### 🐛 Bug Fixes 🐛

* change stream name ([51b66a1](https://github.com/AtomiCloud/nitroso.zinc/commit/51b66a15a77299b5ac3264b42447ed4db4e26280))

## [1.5.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.4.0...v1.5.0) (2023-12-12)


### ✨ Features ✨

* OTEL redis support ([4606ef1](https://github.com/AtomiCloud/nitroso.zinc/commit/4606ef1f945eb86ece4805aa536da4235254d171))

## [1.4.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.3.1...v1.4.0) (2023-12-06)


### ✨ Features ✨

* base values don't use fullnameOverride ([90d7663](https://github.com/AtomiCloud/nitroso.zinc/commit/90d76631c07afba0d84a91c97c9fd1616c678af5))

## [1.3.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.3.0...v1.3.1) (2023-12-06)


### 🐛 Bug Fixes 🐛

* use fullnameOverride ([3ff12cc](https://github.com/AtomiCloud/nitroso.zinc/commit/3ff12ccd6f3f75b109ef81f6140a88a5671a2bc2))

## [1.3.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.2.0...v1.3.0) (2023-12-06)


### ✨ Features ✨

* ARM iamges ([419581e](https://github.com/AtomiCloud/nitroso.zinc/commit/419581ee318cbeaf2e146d0dbf7511a6bbc59747))


### 🐛 Bug Fixes 🐛

* ARM build for .NET ([020e458](https://github.com/AtomiCloud/nitroso.zinc/commit/020e458611f2c037a6cb6e45851e9658440c4436))
* remove TARGETARCH from ef binary ([72be07d](https://github.com/AtomiCloud/nitroso.zinc/commit/72be07d798b51a4b5d9764905f0c67c335bc4873))

## [1.2.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.1.0...v1.2.0) (2023-12-06)


### ✨ Features ✨

* booking controller streams to redis ([d645375](https://github.com/AtomiCloud/nitroso.zinc/commit/d645375d3dad3380b60580ce861239518eb40dd3))

## [1.1.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.4...v1.1.0) (2023-12-03)


### ✨ Features ✨

* booking ([6c1d218](https://github.com/AtomiCloud/nitroso.zinc/commit/6c1d2185b9c915f75e898c8b48134da1bf6ca19d))
* initial prototype ([693a9d7](https://github.com/AtomiCloud/nitroso.zinc/commit/693a9d785bcefc7051dfdde7c4e3ed4d3bbf4d0f))
* passenger ([6397cca](https://github.com/AtomiCloud/nitroso.zinc/commit/6397cca33162b9d0f910552e27761f020c87fa0b))
* schedules ([097ccce](https://github.com/AtomiCloud/nitroso.zinc/commit/097ccce8cb2b5dd71cf7449e18bdb27e90965046))
* timings ([fdd4720](https://github.com/AtomiCloud/nitroso.zinc/commit/fdd4720ece88eb96ac35ed772450e3fab0464803))


### 🐛 Bug Fixes 🐛

* all roslyn warnings ([35242fa](https://github.com/AtomiCloud/nitroso.zinc/commit/35242fa3a6928488a8b06441e5fa670ce3ed06b5))

## [1.0.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.3...v1.0.4) (2023-11-25)


### 🐛 Bug Fixes 🐛

* allow tmp folder mount ([0bf5a63](https://github.com/AtomiCloud/nitroso.zinc/commit/0bf5a633250fcb6dea623ca7e0f7e65729184999))

## [1.0.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.2...v1.0.3) (2023-11-24)


### 🐛 Bug Fixes 🐛

* enable SSL for production ([a8b1773](https://github.com/AtomiCloud/nitroso.zinc/commit/a8b1773e86fd0845c10c06c54504d318f7fb566c))

## [1.0.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.1...v1.0.2) (2023-11-24)


### 🐛 Bug Fixes 🐛

* remove migration TTL ([be0c6ac](https://github.com/AtomiCloud/nitroso.zinc/commit/be0c6acc5f3c099ceb2235fd315a8d7490c27c97))

## [1.0.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.0...v1.0.1) (2023-11-24)


### 🐛 Bug Fixes 🐛

* enable flag for helm chart ([9916df4](https://github.com/AtomiCloud/nitroso.zinc/commit/9916df4a3654d4977c6d1e2f3003c1d7aaf13036))
* incorrect lock file ([b026fac](https://github.com/AtomiCloud/nitroso.zinc/commit/b026fac7e0285480b0c8994b80a09ef9cd300937))

## 1.0.0 (2023-11-24)


### ✨ Features ✨

* initial commit ([05891bf](https://github.com/AtomiCloud/nitroso.zinc/commit/05891bff739f01d25aaba95e3ab0d8f7ebb62b8c))


### 🔼 Dependency Upstreams 🔼

* update dotnet-ef and fluent validation ([17d3d10](https://github.com/AtomiCloud/nitroso.zinc/commit/17d3d100ccba844577f41815e778626be8387ad3))
