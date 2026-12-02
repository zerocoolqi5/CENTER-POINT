# AGENTS.md — rules for coding agents (Codex, Claude, others)

Read `docs/CORE-ARCHITECTURE-V1.0.md` before any change. It is the binding reference; if a request conflicts with it,
stop and ask the owner instead of guessing.
The single architecture supervisor is Claude; ChatGPT is an adviser. If instructions conflict, follow this
document and the supervisor's review, and ask the owner.

Hard rules:
1. Never put secrets (Supabase service_role key, DB passwords, bot tokens) in code, config, CI or logs. Only the
   Supabase URL and the publishable key may appear in clients. The V13 repo is public.
2. Never change existing database objects in place. New migration file in `supabase/migrations/` + rollback in
   `supabase/rollback/`; additive and idempotent; run `bash tests/db/run.sh` and make it pass.
3. Money, stock and customer writes go through RPC functions (`cp_take_stock`, `cp_return_stock`,
   `cp_upsert_customer`, existing `create_invoice`, `adjust_stock`, `complete_order`). Never `update products set stock`.
4. Respect unit ownership: Store & Sales writes store tables; V13 writes maintenance tables; CORE tables only via RPC.
   Do not create parallel tables (no `sales`, `spare_parts`, `maintenance_orders` tables).
5. V13: keep every feature in §7 of the architecture working (transfer, repair tools, sidebar, update mechanism with
   mandatory SHA-256 and x64/x86 assets, Store WebView2 isolation). Build x64 and x86; CI must pass.
6. Arabic UI in clear Iraqi Arabic; accept Arabic-Indic digits in numeric/phone inputs.
7. Update `CHANGELOG.md`. Keep pull requests small and single-purpose; state which architecture sections you touched.
8. Review: every pull request is reviewed by the architecture supervisor (Claude) against §12 and §7 before the owner
   approves. Include in the PR: what changed, which sections, how you tested, how to roll back. Do not merge, tag a
   release, or run migrations on production yourself.
