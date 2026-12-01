# Everywhere Data & Telemetry Architecture Reference

**Last updated:** November 2026

This document describes the client-side data flows, local storage, diagnostics, and anonymous telemetry implemented in the open-source **Everywhere** desktop application so users and contributors can audit how the client handles data in code.

For the full, authoritative legal Privacy Policy governing the Everywhere website, accounts, cloud relay, billing, and user privacy rights (including GDPR, UK GDPR, CCPA, and PIPL), please refer to:
- **Privacy Policy (English):** https://everywhere.sylinko.com/policies/privacy
- **隐私政策（简体中文）：** https://everywhere.sylinko.com/zh/policies/privacy

---

## 1. Local-First Processing & Optional Online Services

- **Local Storage:** Chats, prompts, local usage statistics, settings, logs, and caches are stored locally on your device (by default under `%APPDATA%\Everywhere` and `%USERPROFILE%\.everywhere`, or platform equivalents). Account OAuth tokens and API keys are stored using your operating system's credential manager or encrypted secret store.
- **Screen Context & Input Capture:** Screen content, UI automation trees, screenshots, and text selections are accessed only when explicitly triggered by you (via shortcuts, element selection, text selection toolbar, or explicit tool approvals) and are not passively recorded in the background.
- **Model Providers (Local / BYOK vs. Official Gateway):**
  - If you use local models (such as Ollama) or third-party providers with your own API keys (BYOK), requests and attached context are sent directly to your configured endpoint and never pass through Everywhere Cloud servers.
  - Optional account sign-in, official AI gateway relay (pass-through processing with no model training, no permanent prompt/completion storage, and billing/abuse metadata only), official web search, and optional cloud chat sync are governed by the online [Privacy Policy](https://everywhere.sylinko.com/policies/privacy).

---

## 2. Diagnostics & Crash Reporting (Sentry)

Everywhere uses **Sentry** solely for stability monitoring and opt-in runtime diagnostics. Source code for telemetry wiring lives in `Telemetry.cs` and `Entrance.cs`.

- **Pseudonymous Device Identifier:** On first launch, the client generates a random UUIDv7 identifier (`DeviceId`, stored locally in `.device_id` under local application data) and attaches it as `user.id` for crash deduplication. `Username`, `Email`, and `IpAddress` are explicitly cleared (`null`) on the Sentry scope.
- **When `Settings → Common → Diagnostic data` is On:**
  - Unhandled exceptions and filtered error logs (`Warning` and above from `Everywhere.*`), Sentry session tracking, SDK breadcrumbs, OpenTelemetry runtime traces (`Everywhere.*`, sampled at 20% in release builds and containing structural attributes such as model IDs and token counts—never chat message contents), and `System.Diagnostics.Metrics` measurements (`SettingsBase`, `ChatService`, `ChatWindowViewModel`, `Everywhere.Terminal`) are reported over HTTPS.
- **When `Settings → Common → Diagnostic data` is Off:**
  - `Telemetry.IsDiagnosticDataEnabled` becomes `false`.
  - **Suppressed immediately:** OpenTelemetry traces, `System.Diagnostics.Metrics` measurements, new Sentry breadcrumbs, and logs below `Warning` level.
  - **Retained for stability:** Essential crash/error reports, `Warning` and higher severity error logs, and Sentry session health.
- **Environment Variable Master Switch:** Setting `EVERYWHERE_DISABLE_TELEMETRY=1` (or `true` / `yes`) or `DO_NOT_TRACK=1` (or `true`) disables all telemetry, including skipping Sentry initialization at startup.

---

## 3. Anonymous Daily Availability, Activity & Engagement Counts

To measure aggregate usage, background-only rate, and version adoption without tracking persistent device identities across time or relying on third-party product analytics SDKs, Everywhere sends a minimal unauthenticated ping (`schemaVersion` `"1.0"`) to `/telemetry/v1/ping` (implemented in `ActivityTelemetryService.cs`) when a cloud endpoint is configured:

- **Rotating Period Hashes (No Persistent ID Sent):** Instead of transmitting `DeviceId`, the client computes one-way truncated SHA-256 hashes locally:
  - `dayId`: first 16 lowercase hex characters of `SHA256(DeviceId + ":" + YYYY-MM-DD)` (rotates every UTC day);
  - `weekId`: first 16 lowercase hex characters of `SHA256(DeviceId + ":" + YYYY-Www)` (rotates every ISO-8601 week, starting Monday UTC);
  - `monthId`: first 16 lowercase hex characters of `SHA256(DeviceId + ":" + YYYY-MM)` (rotates every UTC month).
- **Three Event Tiers & Frequency:** At most once per UTC day per event tier (`alive` on background check-in with randomized startup jitter; `active` on genuine local keyboard/pointer input in a UI window; and `engaged` on invoking the OpenTelemetry standard `gen_ai.invoke_agent` operation), plus one additional report if you upgrade to a different app version on the same UTC day (reusing the same `dayId`, `weekId`, and `monthId` so unique counts are never inflated).
- **Allowlisted Payload Fields Only:** `schemaVersion`, `event` (`alive` | `active` | `engaged`), `dayId`, `weekId`, `monthId`, `version`, `channel` (`stable` | `canary` | `debug` | `unknown`), `distribution` (e.g., `direct`, `msstore`, `portable`), `os`, `osVersion`, `arch`, `locale`, and a coarse local install-age bucket `tenure` (`day0`, `day1`, `day2_6`, `day7_29`, `day30_plus`). The edge worker reads only the 2-letter country code (`request.cf.country`) and does not persist IP addresses, account IDs, or OAuth tokens.
- **Opt-Out:** Disable **Settings → Common → Advanced → Share Anonymous Activity** at any time (takes effect immediately, independently of crash/diagnostic reporting), or set the environment variable `EVERYWHERE_DISABLE_TELEMETRY=1` (or `true` / `yes`) or `DO_NOT_TRACK=1` (or `true`) to disable all telemetry globally.

---

## 4. Routine Network Requests & Link Previews

- **Link Icons & Hover Previews:** Visible chat links can load the site's `/favicon.ico` without sending the link's path, query string, or fragment. Hovering can request the linked page without its fragment and load a cover image. Links with a query string make no automatic icon or preview requests; their hover card shows only the domain. Opening or copying still uses the full URL. Requests use your configured proxy, do not send browser cookies or a referrer, and do not run website scripts. Results are cached in memory. To stop these requests, turn off **Load link icons and previews** in the chat window settings.
- **Updates, Announcements & Model Catalogs:** Depending on your configuration and feature usage, the client periodically fetches release metadata (`download.sylinko.com` / GitHub Releases), device/account announcements (`notifications/v1`), preset model catalogs (`https://models.dev/api.json` and the official model catalog), and on-demand tool runtimes or user-configured MCP/search services.

---

## Contact

For privacy inquiries or requests under the Privacy Policy, please contact **contact@sylinko.com** (or **support@sylinko.com**).
