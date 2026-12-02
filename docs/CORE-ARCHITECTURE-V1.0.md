# CENTER POINT CORE ARCHITECTURE V1.0

| | |
|---|---|
| Status | **Approved baseline** — the reference for all development and review |
| Date | 2026-12-01 |
| Owner | Center Point (شركة سنتر بوينت للاتصالات) |
| Applies to | Supabase database, website + admin panel (Store & Sales unit), CENTER POINT V13 (Maintenance unit), future CENTER POINT BUSINESS |
| Change rule | Any change to this document needs the owner's approval and a new version number (V1.1, V2.0) |

> **ملخص بالعربي:** هذي الوثيقة هي المرجع الرسمي لنظام CENTER POINT. أي تطوير بالمتجر أو V13، سواء سواه مبرمج أو Codex،
> لازم يمشي حسب قواعدها، وينراجع عليها قبل ما ينقبل. النظام: قاعدة بيانات وحدة (Supabase) ونظام رئيسي موحّد (CORE)
> ووحدتين تابعة له: المتجر والبيع، والصيانة (V13). وظائف V13 الحالية (النقل والصيانة والأدوات والتحديث) ممنوع تنكسر.

---

## 0. Vision (الرؤية)

نبني نظاماً صحيحاً من الأساس، ونطوّره خطوة بخطوة.

| Principle | المبدأ |
|---|---|
| Unified database and administration | موحّد في قاعدة البيانات والإدارة |
| Professional sales, stock and maintenance | احترافي في المبيعات والمخزون والصيانة |
| Secure accounts and permissions | آمن في الحسابات والصلاحيات |
| Fast and stable in daily operation | سريع ومستقر في التشغيل |
| Integrated website, Windows app and Android app | متكامل بين الموقع وبرنامج Windows وتطبيق Android |
| Ready to scale and to add AI | قابل للتوسع وإضافة الذكاء الاصطناعي |
| Competitive with commercial systems | قابل للمنافسة مع الأنظمة التجارية |

Working rule: the supervisor states every error openly, proposes better solutions, and warns before any risky change.

---

## 1. Goals and non-goals

**Goals**
1. One source of truth for products, stock, customers, invoices, payments, staff and settings.
2. Two independently deployable units that share that truth: **Store & Sales** and **Maintenance (V13)**.
3. A unit failing or being updated must not stop the other unit.
4. Every money or stock change is traceable (who, what, when) and race-safe.
5. Keep every existing V13 feature working exactly as today.

**Non-goals (V1.0)**
- No custom backend server, Kubernetes, message queues or microservices. Supabase is the platform.
- No offline mode yet (comes with CENTER POINT BUSINESS; see §11).
- No automatic actions by AI on money or stock (see §10).

## 2. System overview

```
            ┌──────────────────────── CENTER POINT CORE ───────────────────────┐
            │ staff & permissions · customers · products & stock · unified      │
            │ invoices & payments · dashboard & reports · settings · audit      │
            └───────────────────────────────────────────────────────────────────┘
   Store & Sales unit                    Unified API layer                Maintenance unit (V13)
   website (public)          ──►  Supabase Auth  (per-staff login)   ◄──  repair tickets, parts,
   admin panel / POS         ──►  RPC functions  (all writes)        ◄──  labour, transfer tools
   phone (installed PWA)     ──►  RLS policies   (enforced in DB)    ◄──  (C# WinForms + WebView2)
                                  Edge Functions (secrets only)
                                          │
                                  Supabase PostgreSQL (single DB)  + Storage (images)
```

| Layer | Technology | Lives in |
|---|---|---|
| Database | Supabase PostgreSQL, project `qewwjfhuhzyvjjkhsmrv` | `supabase/migrations/*.sql` |
| API | Supabase Auth + PostgREST + RPC (SQL functions) + RLS + Edge Functions | same migrations; `supabase/functions/` |
| Store & Sales | static HTML/JS on Netlify `https://centerpoint-tech.netlify.app` (index.html, admin.html) | website repo |
| Maintenance | CENTER POINT V13, C# .NET 8 WinForms, x64 + x86 | public repo `zerocoolqi5/center-point` |

## 3. Units and ownership

| Unit | Owns (writes) | Reads |
|---|---|---|
| **CORE** (shared) | `admins`, `permissions`, `settings`, `audit_log`, `customers`, `products`, `categories`, `stock_movements`, `device_models`, `product_compat`, `invoices`, `invoice_items`, `payments`, `branches`, `warehouses`, `notifications` | — |
| **Store & Sales** | `orders`, `order_items`, `order_log`, `offers`, `feedback`, `delivery_zones`, `suppliers`, `purchase_invoices`, `purchase_items`, `expenses`, `returns`, `return_items` | all CORE |
| **Maintenance (V13)** | `repairs`, `repair_log`, `repair_parts`, `transfer_jobs` | all CORE |
| Reports | views only: `cp_sales`, `cp_maintenance_orders`, `cp_customer_history` | everything |

Rules:
- A unit **writes only its own tables directly**. CORE tables are changed **only through RPC functions** (e.g. `cp_take_stock`, `cp_upsert_customer`, `create_invoice`).
- A unit may read another unit's tables; it never updates or deletes them.
- Names are fixed. Do not add parallel tables for the same fact (no `sales` table — sales are `invoices` with `source='sale'`; no `spare_parts` table — parts are `products`; repairs stay `repairs`).

## 4. Data model (V1.0)

Full column lists: `docs/SPEC.md` and the migrations. Key decisions:

1. **Unified invoices.** One `invoices` table for every invoice: `source` ∈ `sale | repair | online`, optional `repair_id`, `order_id`, `customer_id`, `branch_id`. Lines in `invoice_items` with `kind` ∈ `product | part | labor | transfer | other`. Payments and deposits in `payments`. One numbering, one print layout.
2. **One customer record.** `customers.phone` is unique and normalized by `cp_norm_phone()` to `9647XXXXXXXXX` (Arabic-Indic and Persian digits accepted). Never create a customer without going through `cp_upsert_customer`.
3. **Stock = movements.** `products.stock` changes only through `cp_take_stock` / `cp_return_stock` (or existing `adjust_stock`, `create_invoice`, `complete_order`), each writing a `stock_movements` row. Never `update products set stock = …` from a client.
4. **Last-unit protection.** `cp_take_stock` is one conditional `UPDATE … WHERE stock >= qty`; the loser gets `نفدت الكمية` (SQLSTATE P0001). Tested with 2 and 10 concurrent sessions.
5. **Repairs.** `code` is unique and non-guessable (`cp_new_repair_code()`, e.g. `R7KX2Q9`). Device data: `imei`, `serial_no`, `device_brand`, `device_model`, `accessories`, `received_at`, `delivered_at`. Parts used go to `repair_parts` and take stock via `cp_take_stock`. Labour is an `invoice_items` line with `kind='labor'`.
6. **Orders.** `fulfillment_status` ∈ `new | preparing | ready | out_for_delivery | delivered | cancelled`, `courier`, `delivered_at`. A delivered order becomes an `invoices` row with `source='online'`.
7. **IDs.** Existing tables keep `bigint` ids. New tables use `uuid` (`gen_random_uuid()`), plus `created_at`, `updated_at`, `created_by`. Imported records carry `legacy_ref` (unique) so imports are idempotent.
8. **Branches/warehouses.** Seeded with one `main` row; columns are nullable (null = main) so today's code keeps working.
9. **Images.** Move to Supabase Storage; tables keep `image_url`. The old base64 `products.image` stays until the website reads `image_url`.

## 5. API layer (how every program connects)

1. **No direct database connections** from any app. Everything goes over HTTPS to Supabase.
2. **No secrets in any client or repo.** Only the Supabase URL and the *publishable* key may appear in client code. The `service_role` key, database passwords and bot tokens live only in Supabase (Edge Function secrets). V13's repo is public: treat every line as published.
3. **Per-person login.** Every staff member signs in with their own Supabase Auth account. Public sign-up is **disabled**. Roles: `owner`, `staff` (from `admins`); finer rights in `permissions(role, module)`.
4. **All writes that touch money, stock or customers go through RPC functions.** RPCs are `SECURITY DEFINER`, `set search_path = public`, check `cp_is_staff()` / `cp_is_owner()` first, validate inputs, and raise clear Arabic errors.
5. **RLS on every table.** Anonymous visitors: read public products/offers/categories/delivery zones, call `place_order`, `track_order`, `track_repair`, insert feedback. Nothing else.
6. **Edge Functions** only for work that needs a secret or an external service: Telegram notifications, creating staff accounts, scheduled backups/health checks.
7. **Errors.** Clients show the RPC's Arabic message; they never retry a money operation automatically.

## 6. Database change process

- Every change is a new, numbered file in `supabase/migrations/` (`YYYYMMDDHHMMSS_name.sql`) with a matching `supabase/rollback/*.down.sql`. Never edit a migration that has run on production.
- **Additive by default:** `create … if not exists`, `add column if not exists`, new function names. Dropping/renaming/retyping a column needs a written plan, a backup, and the owner's approval.
- Guard references to existing objects (check `information_schema`; skip with `RAISE NOTICE 'CP: skip …'`).
- Each migration must run twice with no change (idempotent) and pass `tests/db/run.sh` (stub DB + RLS + race tests) before review.
- Production order: backup → pre-checks (`docs/README-ar.md` step 2) → run migrations in order → smoke test website, admin, V13 → keep notes of any `CP: skip`.

## 7. V13 protection rules (must not break)

V13 is in daily use. Any change to V13 must keep all of the following working, and the reviewer checks each item:

1. **Phone transfer:** ADB, MTP and iPhone flows, progress and cancel; `opBusy` blocks updates during a job.
2. **Maintenance & tools:** Repair Center, Smart Recovery, Firmware Manager, flashing guidance, diagnostics. Safety stance unchanged: no FRP/lock bypass, no automatic format/flash, manual confirmation for data-affecting actions.
3. **Navigation:** sidebar groups (نقل الهواتف · الصيانة والأدوات · إدارة المحل · المتجر الإلكتروني), `ShowPage`, all existing buttons in place.
4. **Updates (13.9+):** SHA-256 fingerprint is mandatory (no fingerprint → no install); x64 asset `CenterPoint-Transfer.exe` + `.exe.sha256`; x86 asset `CenterPoint-Transfer-x86.exe.update` + `.update.hash` (names must not end in `.exe`/`.sha256` so 13.8 clients ignore them); `.bak` backup and restore on copy failure. Never break the update path for older installed versions.
5. **32-bit support:** every release builds win-x64 and win-x86.
6. **Store section:** separate WebView2 (own data folder under `%LOCALAPPDATA%\CenterPoint\StoreWebView2`), only `centerpoint-tech.netlify.app` inside, no `WebMessageReceived`, no password autosave, logout clears the session.
7. **No secrets, no service_role key, no DB passwords** in V13 code, settings or CI.
8. **Version bump** touches all of: `CenterPoint.csproj`, `CenterPoint_Setup.iss`, footer/title strings, `ui/index.html`, `tests/verify_release.py`, `CHANGELOG.md`.
9. **CI must pass:** `tests/static_checks.py`, `tests/verify_release.py`, `tests/check_ui_js.py`, `dotnet build` (x64 and x86).
10. Existing local data files (`customers.json`, `inventory.json`, `invoices.json`, `tickets.json`) are **not deleted**. After migration to Supabase they become read-only history until the owner decides otherwise.

## 8. Security baseline

- Supabase Auth sign-up disabled; strong passwords; owner account with MFA where possible.
- RLS enabled on all tables; owner-only for `admins`, `permissions`, `audit_log` reads, supplier/purchase/expense writes, payment updates/deletes.
- `audit_log` is written by trigger only (invoices, payments, products).
- Website: CSP, HSTS, `X-Frame-Options: DENY` (netlify.toml); libraries self-hosted and version-pinned under `/vendor/`; all DB text inserted into pages escaped.
- Tracking RPCs: non-guessable codes + phone check; add rate limiting in phase 3.
- GitHub: 2FA on the owner account; protect `v*` tags.

## 9. Delivery phases

| Phase | Scope | Exit criteria |
|---|---|---|
| 0 Preparation | backup, export current SQL, private repo for CORE with `supabase/migrations` | backup verified; schema checks returned expected types |
| 1 CORE | migrations 0100–0800, auth/permissions, audit, daily backups | migrations applied; website + V13 smoke tests pass |
| 2 Stock & products | barcodes, models, warehouses, purchases, images to Storage, V13 inventory import | stock only changes via movements; images load from Storage |
| 3 Store & sales | unified invoices/payments, POS and orders call `cp_take_stock`, returns, expenses, delivery zones, Telegram alerts, V13 invoice import | no client writes stock directly; profit report uses purchases + expenses |
| 4 V13 maintenance | tickets read/write Supabase (via WebView2 page or C# RPC client), parts, labour on unified invoice, ticket import | all §7 checks pass; repair → invoice end to end |
| 5 Admin & monitoring | staff screen, full reports, health page + Telegram on failure, restore test | monthly restore test documented |
| Later | AI dashboard (read-only), CENTER POINT BUSINESS offline + sync centre, more branches | separate design |

## 10. AI and automation rules

- AI features use a **read-only** database role/views. They may analyse sales, low stock and unusual patterns and **propose** actions.
- Any action that changes money, stock, prices or customer data requires a signed-in staff member with the right permission to approve it; the approval is in `audit_log`.
- Coding agents (Codex, Claude, others) follow `AGENTS.md` and this document; their pull requests get the same review as human ones.

## 11. Future: offline (CENTER POINT BUSINESS)

When offline work is built: Supabase stays the master; local SQLite caches; every row uses uuid + `updated_at`; stock syncs as movements (append-only), never as absolute values; a sync centre shows synced / pending / failed operations. Not part of V1.0.

## 12. Review checklist (every pull request)

- [ ] Follows unit ownership (§3) and naming; no duplicate tables for the same fact.
- [ ] Money/stock/customer writes go through RPCs; no direct `stock =` updates.
- [ ] New/changed tables have RLS; RPCs check role and set `search_path`.
- [ ] No secrets in code, config, CI or logs.
- [ ] Migrations are new files, additive, idempotent, with rollback and passing tests.
- [ ] V13: every item in §7 still works; CI green for x64 and x86.
- [ ] Arabic UI text is clear Iraqi Arabic; Arabic-Indic digits accepted in inputs.
- [ ] `CHANGELOG.md` updated; version bumped where needed.

## 13. Roles and workflow

| Role | Who | Responsibility |
|---|---|---|
| Owner | Center Point owner | Final approval of every merge, migration on production and change to this document |
| Architecture supervisor & reviewer | Claude | Owns this document; reviews every change against §12; may reject; proposes document updates (V1.x) for owner approval |
| Implementers | Codex and the shop's programmers | Build features in small pull requests that follow `AGENTS.md` and this document |
| Technical adviser | ChatGPT | Second reviewer and adviser; proposals go to the supervisor and enter this document only after owner approval. Does not give instructions to implementers directly |
| Consultation | Whole team (owner, Claude, Codex, programmers, ChatGPT) | Design questions are discussed together; the agreed result is written into this document before code starts |

Flow for every change:
1. **Task** — owner or supervisor writes the task, naming the phase (§9) and sections affected.
2. **Build** — implementer opens a pull request (or sends a diff/zip) with tests and a short note: what changed, which sections, how it was tested, rollback.
3. **Review** — supervisor checks §12 and §7, runs the tests, and replies: **Approved**, **Changes requested** (numbered list, each tied to a section), or **Rejected** (with reason).
4. **Approve** — owner gives final approval; only then merge, tag a release, or run a migration on production.
5. **Record** — CHANGELOG updated; any design decision added to this document with a new version number.

Nobody, human or AI, runs migrations on the production database or publishes a V13 release without steps 3 and 4.
