# Repository Index Format v2 & Ecosystem Architecture

This specification defines static mod repository **format 2**, cold version sharding, standalone signed revocation lists, build provenance metadata, abuse reporting, and client trust tiers in `Everywhere`.

---

## 1. Compatibility & Migration Policy

- **Read-side compatibility**: Clients read both `format: 1` and `format: 2` `index.json` documents simultaneously:
  - `format: 1` indexes use struct-serialized canonical signing (`everywhere-mod-index-v1\n`) and permit inline `data:` icons up to `32 KiB` (`32,768` bytes).
  - `format: 2` indexes use raw `JsonNode` canonical signing (`everywhere-mod-index-v2\n`) and require external icon URLs or relative assets (up to `256 KiB`).
- **Write-side default**: `Build.BuiltInMods.targets` emits `format: 2` for built-in embedded mod catalogs. `Everywhere.Modding.Sdk` (`ModIndexBuilder`) supports both `format: 1` and `format: 2`, with `inlineVersionLimit` defaulting to `1` when `format: 2`.

---

## 2. Raw `JsonNode` Canonical Signing (`format: 2`)

To ensure forward compatibility with unknown optional properties added by future publishers without invalidating signatures on older clients (and vice versa):

1. Parse the raw UTF-8 `index.json` bytes into a JSON DOM (`JsonNode` / `JsonObject`).
2. Remove **only** the top-level `"signature"` property (preserving all unknown fields and all explicit `null` values, such as `null` entries in `metadata.sortValues`).
3. Recursively sort every JSON object's keys in ordinal order (`StringComparer.Ordinal`). Array element order is preserved.
4. Serialize compactly (no whitespace/indentation) as UTF-8 with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` (`JSON.stringify` equivalent without escaping non-ASCII or `+`/`/`/`=` unnecessarily).
5. Prepend the UTF-8 domain-separation header:
   - Repository indexes (`format: 2`): `"everywhere-mod-index-v2\n"`
   - Revocation lists (`format: 1`): `"everywhere-mod-revocations-v1\n"`
6. Sign/verify with ECDSA P-256 (`NIST P-256`, SHA-256) in IEEE P1363 fixed-field concatenation format (`r || s`, 64 raw bytes), encoded as `"ecdsa-p256:" + base64(...)`.

Every listed `artifact` version (both inline in `index.json` and inside cold shards) continues to carry its own ECDSA P-256 signature (`everywhere-mod-artifact-v1\n{modId}\n{normalizedVersion}\n{sha256Hex}\n{size}`) when signed.

---

## 3. External Icons (`format: 2`)

- Inline `data:` URIs are **rejected** in `format: 2` indexes (`InvalidIcon`).
- Icons must be relative asset references or `https://` URLs with a decoded size limit of `256 KiB` (`262,144` bytes).
- SDK emission rules (`ModIndexBuilder`, when `format: 2`):
  - **`release` layout**: Extracts the latest version's icon to `release-assets/<latestTag>/icon<ext>` and sets `icon` to `"../<latestTag>/icon<ext>"` (already uploaded alongside the immutable package release tag).
  - **`directory` layout**: Copies the latest version's icon to `icons/<modId><ext>` and sets `icon` to `"icons/<modId><ext>"`.
- Built-in / embedded `format: 2` mods resolve relative icon paths asynchronously through `IModRepositorySource.ReadAssetBytesAsync`.

---

## 4. Cold Version Sharding (`inlineVersionLimit`)

To keep hot `index.json` payloads bounded as mods accumulate many releases:

- **Hot subset (`index.json`)**:
  - Always includes **all** versions referenced by `channels` (e.g., `stable`, `preview`, `beta`).
  - Also includes the newest `inlineVersionLimit` versions (descending SemVer order; defaults to `1` in `format: 2`, `null`/unbounded for `format: 1`).
  - Sets `totalVersionCount` to the total number of versions across hot and cold storage.
- **Cold shard (`ModVersionCatalog`, `format: 2`)**:
  - Written only when `hotVersions.Length < allVersions.Length`.
  - Contains `{ "format": 2, "modId": "<id>", "versions": [ ...all versions... ] }` with full version metadata (`readme`, `licenseUrl`, `entry`, `provenance`, `artifact` including `signature`).
  - **Immutable package releases + mutable per-mod metadata tag**:
    - Package release tags (`<modId>-<version>`) remain **strictly immutable**.
    - In `release` layout, cold shards are emitted at `release-assets/<modId>/versions.<sha8>.json` (referenced as `../<modId>/versions.<sha8>.json`), hosted under a dedicated mutable per-mod GitHub/Gitee release tag `<modId>` that mirrors `<modId>` metadata.
    - In `directory` layout, cold shards are emitted at `versions/<modId>.json`.
  - **Cryptographic anchoring in hot `index.json`**:
    - `versionsUrl`: Relative or HTTPS URL to the cold shard.
    - `versionsSha256`: Full 64-character lowercase hex SHA-256 digest of the exact shard UTF-8 bytes.
    - `totalVersionCount`: Total version count.
- **Client resolution & self-healing CDN retry (`HttpModSource.FetchVersionsAsync`)**:
  1. Check content-addressed disk cache (`<CacheDirectory>/versions/<sha256>.json`). Verify SHA-256 + artifact signatures before returning.
  2. Otherwise fetch from mirror-aware URL candidates, verify exact SHA-256 + artifact signatures, and atomically write to content-addressed cache.
  3. On transient `404` or `VersionCatalogHashMismatch` (for example due to stale CDN `index.json` edge cache or tag update races), force-refresh `index.json` once and retry with `?v=<sha8>` and `Cache-Control: no-cache`.
  - `ModManager` performs **lazy hydration**: normal catalog browsing/updates only read hot `index.json`; `FetchAllVersionsAsync` / `PlanTargetAsync` fetches the cold shard only when a target version or dependency range cannot be satisfied from inline hot versions.

---

## 5. SLSA Build Provenance (`provenance`)

Each `ModIndexVersion` may carry an optional `provenance` object (`ModArtifactProvenance`):

```json
{
  "type": "github-attestation-slsa-v1",
  "repository": "alice/everywhere-translator",
  "commit": "0123456789abcdef0123456789abcdef01234567",
  "workflow": ".github/workflows/release.yml",
  "verifiedAt": 1795300000
}
```

- `type`: Must currently be `"github-attestation-slsa-v1"`.
- `repository`: Validated `owner/repo` GitHub slug.
- `commit`: 40-character lowercase hex Git commit SHA.
- `workflow`: Repository-relative workflow path without traversal segments.
- `verifiedAt`: Non-negative Unix timestamp in seconds.

Provenance is anchored inside the signed `index.json` (and cold `versions.<sha8>.json`), allowing clients to display verified source commit links without contacting external attestation APIs at runtime.

---

## 6. Independent Signed Revocations (`revocations.json`)

Revocations act as an asynchronous security kill-switch decoupled from index rebuild cadence:

- **Index anchor (`format: 2`)**:
  ```json
  "revocations": {
    "url": "revocations.json",
    "minGeneratedAt": 1795300000
  }
  ```
  - When `index.Revocations` is declared, `revocations.json` becomes **mandatory** (HTTP 404 is rejected, blocking 404-stripping attacks) and `revocations.generatedAt` must be `>= index.Revocations.MinGeneratedAt` as well as monotonically non-decreasing across cached client snapshots (blocking rollback attacks).
  - For legacy `format: 1` signed sources or `format: 2` indexes omitting `revocations`, clients probe `./revocations.json` best-effort and tolerate 404.
- **Document format (`ModRevocationList`)**:
  - `format: 1`, `id` (must match repository `index.Id`), `generatedAt`, `publicKey`, `signature` (ECDSA P-256 over `"everywhere-mod-revocations-v1\n"`), and `revocations[]`.
  - Each entry specifies `id`, `modId` and/or `sha256[]`, optional `versions[]`, `severity` (`critical` | `high` | `moderate`), `action` (`disable` | `warn`), `revokedAt`, localized `reason`, and optional HTTPS `advisoryUrl`.
- **Client enforcement (`ModManager`)**:
  - Persists the latest verified `OfficialRevocations` snapshot in `mods-state.json` for immediate offline enforcement at startup.
  - On startup and source refresh, automatically disables any installed mod matching an official `disable` revocation (persisting `ModRevoked` diagnostics), prevents re-enabling (`SetEnabledAsync(true)`), and blocks installing, batch-importing, or rolling back to revoked versions or archive SHA-256 digests (by both version and `PackageSha256`).

---

## 7. Abuse Reporting (`abuseReportUrl`)

A `ModIndex` may declare an HTTPS `abuseReportUrl` template supporting `{modId}`, `{version}`, and `{sourceUrl}` placeholders (URL-encoded on substitution). `ModDetailPage` exposes a **Report Abuse** action when configured.

---

## 8. Client Trust Tiers & Distribution Paths

Clients surface provenance and trust state explicitly without conflating official distribution with third-party authorship:

1. **Official First-Party**: `BuiltInSourceId` (`builtin`) or `OfficialSourceId` (`official`, signed) **with** a reserved first-party mod ID (`IsReservedSourceId(modId)` — exact `everywhere`, `everywhere.` / `everywhere-` / `everywhere_`, or containing `sylinko`). Exclusively receives the filled primary official verification badge.
2. **Community on Official Registry**: Distributed via the official feed without a reserved ID. Shown with a neutral community badge and a non-alarming notice in install confirmation; displays SLSA verified-build link when `provenance` is present.
3. **Custom Signed Repository**: Verified against a user-added ECDSA P-256 public key.
4. **Unsigned Source / Local Import**: Clearly marked unverified / unsigned.

### Three Publishing Paths & GitHub Topic Discovery

1. **Self-hosted repository**: Author publishes their own `index.json` (signed or unsigned); users add the index URL in **Mods → Sources**.
   - **Discovery convention**: Tag mod repositories with **`everywhere-mod`** and self-hosted index repositories with **`everywhere-mod-registry`** on GitHub so users and search tools can discover community feeds cleanly without central gatekeeping.
2. **Official registry listing**: Community author hosts builds (e.g. GitHub Releases with optional SLSA attestation and Scoop-style `autoupdate`) and submits to `Sylinko/everywhere-mod-registry`.
3. **Official managed source**: Mods developed and built directly inside `Sylinko/everywhere-mods`.
