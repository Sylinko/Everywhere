import crypto from "node:crypto";
import fs from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  collectVerifiedCnbMirrors,
  prepareCnbRelease,
  promoteCnbReleaseAsLatest,
  syncSingleAssetToCnb,
} from "./cnb-release-sync.mjs";
import { parseReleaseTag } from "./release-tag.mjs";

export const DEFAULT_GITHUB_REPOSITORY = "Sylinko/Everywhere";
export const DEFAULT_GITHUB_API_BASE_URL = "https://api.github.com";

const VALID_COMMANDS = new Set([
  "resolve",
  "publish-github",
  "prepare-cnb",
  "sync-cnb-asset",
  "publish-mirrors",
]);

function parseCliArgs(argv) {
  let command;
  let tag;
  let asset;
  let skipUpdateServer = false;

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if ((arg === "--tag" || arg === "-t") && i + 1 < argv.length) {
      tag = argv[++i];
    } else if (arg.startsWith("--tag=")) {
      tag = arg.slice("--tag=".length);
    } else if ((arg === "--asset" || arg === "-a") && i + 1 < argv.length) {
      asset = argv[++i];
    } else if (arg.startsWith("--asset=")) {
      asset = arg.slice("--asset=".length);
    } else if (arg === "--skip-update-server") {
      skipUpdateServer = true;
    } else if (arg && !arg.startsWith("-") && !command) {
      command = arg;
    } else if (arg) {
      throw new Error(`Unexpected CLI argument: ${arg}`);
    }
  }

  if (!command || !VALID_COMMANDS.has(command)) {
    throw new Error(
      `Missing or invalid subcommand '${command ?? ""}'. Expected one of: ${Array.from(VALID_COMMANDS).join(", ")}.`,
    );
  }

  return { command, tag, asset, skipUpdateServer };
}

function isFullCommitSha(value) {
  return typeof value === "string" && /^[0-9a-f]{40}$/i.test(value.trim());
}

function createGitHubHeaders(githubToken) {
  const headers = {
    "Accept": "application/vnd.github+json",
    "User-Agent": "Everywhere-Update-Publisher/1.0",
    "X-GitHub-Api-Version": "2022-11-28",
  };

  if (githubToken) {
    headers.Authorization = `Bearer ${githubToken}`;
  }

  return headers;
}

async function fetchGitHubJson(url, { githubToken, fetchImpl }) {
  const response = await fetchImpl(url, {
    headers: createGitHubHeaders(githubToken),
    signal: AbortSignal.timeout(60_000),
  });
  if (!response.ok) {
    const text = await response.text();
    throw new Error(`GitHub API request failed: ${response.status} ${text}`);
  }

  return response.json();
}

async function resolveGitHubTagCommit({ githubApiBase, githubRepo, tagName, githubToken, fetchImpl }) {
  const refUrl = `${githubApiBase}/repos/${githubRepo}/git/ref/tags/${encodeURIComponent(tagName)}`;
  const ref = await fetchGitHubJson(refUrl, { githubToken, fetchImpl });

  let object = ref?.object;
  for (let depth = 0; depth < 5 && object?.type === "tag" && object?.sha; depth++) {
    const tagUrl = `${githubApiBase}/repos/${githubRepo}/git/tags/${encodeURIComponent(object.sha)}`;
    const tagObject = await fetchGitHubJson(tagUrl, { githubToken, fetchImpl });
    object = tagObject?.object;
  }

  if (object?.type !== "commit" || !isFullCommitSha(object?.sha)) {
    throw new Error(`Could not resolve GitHub tag '${tagName}' to a commit SHA.`);
  }

  return object.sha.trim().toLowerCase();
}

async function loadValidatedGitHubRelease({
  env,
  explicitTag,
  githubToken,
  githubRepo,
  githubApiBase,
  fetchImpl,
}) {
  let releaseUrl;
  let fallbackAssetsUrl;
  if (explicitTag) {
    releaseUrl = `${githubApiBase}/repos/${githubRepo}/releases/tags/${encodeURIComponent(explicitTag)}`;
  } else {
    if (!env.GITHUB_EVENT_PATH) {
      throw new Error("GITHUB_EVENT_PATH is required when tag is not provided.");
    }

    const event = JSON.parse(await fs.readFile(env.GITHUB_EVENT_PATH, "utf8"));
    const eventRelease = event.release;
    if (!eventRelease?.url) {
      throw new Error("release.published event payload is missing release.url.");
    }
    releaseUrl = eventRelease.url;
    fallbackAssetsUrl = eventRelease.assets_url;
  }

  const release = await fetchGitHubJson(releaseUrl, { githubToken, fetchImpl });
  if (release.draft === true) {
    throw new Error(`Refusing to publish draft release '${release.tag_name}'.`);
  }

  const parsedTag = parseReleaseTag(release.tag_name);
  if (Boolean(release.prerelease) !== parsedTag.prerelease) {
    throw new Error(`Release prerelease flag does not match tag channel '${parsedTag.channel}'.`);
  }

  const assetsUrl = release.assets_url ?? fallbackAssetsUrl;
  if (!assetsUrl) {
    throw new Error("Release payload is missing assets_url.");
  }

  const assets = await fetchGitHubJson(`${assetsUrl}?per_page=100`, { githubToken, fetchImpl });
  if (!Array.isArray(assets) || assets.length === 0) {
    throw new Error("Published release must contain at least one asset.");
  }

  const seenNames = new Set();
  for (const asset of assets) {
    if (typeof asset?.name !== "string" || !asset.name.trim()) {
      throw new Error("Published release contains an asset without a valid name.");
    }
    if (seenNames.has(asset.name)) {
      throw new Error(`Published release contains duplicate asset name '${asset.name}'.`);
    }
    seenNames.add(asset.name);
  }

  return { release, parsedTag, assets };
}

function buildReleaseMetadata({ release, parsedTag, assets, verifiedMirrors = new Map() }) {
  return {
    channel: parsedTag.channel,
    version: parsedTag.version,
    releaseId: release.id,
    tagName: release.tag_name,
    publishedAt: release.published_at,
    releaseNotes: release.body,
    id: release.id,
    tag_name: release.tag_name,
    name: release.name,
    body: release.body,
    published_at: release.published_at,
    html_url: release.html_url,
    prerelease: release.prerelease,
    draft: release.draft,
    assets: assets.map((asset) => {
      const verifiedMirrorUrl = verifiedMirrors.get(asset.name);
      return {
        id: asset.id,
        name: asset.name,
        label: asset.label,
        content_type: asset.content_type,
        state: asset.state,
        size: asset.size,
        digest: asset.digest,
        browser_download_url: asset.browser_download_url,
        ...(verifiedMirrorUrl ? { mirrors: { cn: verifiedMirrorUrl } } : {}),
      };
    }),
  };
}

async function publishMetadataToUpdateServer({ metadata, parsedTag, env, fetchImpl }) {
  if (!env.UPDATE_SERVER_URL) {
    throw new Error("UPDATE_SERVER_URL is required.");
  }
  if (!env.RELEASE_ADMIN_SECRET) {
    throw new Error("RELEASE_ADMIN_SECRET is required.");
  }

  const method = "PUT";
  const pathname = `/admin/releases/${parsedTag.channel}/latest`;
  const timestamp = new Date().toISOString();
  const body = JSON.stringify(metadata);
  const signedPayload = [method, pathname, timestamp, body].join("\n");
  const signature = crypto
    .createHmac("sha256", env.RELEASE_ADMIN_SECRET)
    .update(signedPayload)
    .digest("hex");

  const updateServerUrl = new URL(pathname, env.UPDATE_SERVER_URL);
  const response = await fetchImpl(updateServerUrl.toString(), {
    method,
    headers: {
      "Content-Type": "application/json",
      "X-Everywhere-Timestamp": timestamp,
      "X-Everywhere-Signature": `v1=${signature}`,
    },
    body,
    signal: AbortSignal.timeout(60_000),
  });

  if (!response.ok) {
    const text = await response.text();
    throw new Error(`Update server publish failed: ${response.status} ${text}`);
  }
}

async function writeGitHubOutputs(githubOutputPath, entries) {
  if (!githubOutputPath) {
    return;
  }

  const lines = [];
  for (const [key, rawValue] of Object.entries(entries)) {
    const value = String(rawValue);
    if (/[\r\n=]/.test(key) || /[\r\n]/.test(value)) {
      throw new Error(`Invalid GitHub Actions output entry for '${key}'.`);
    }
    lines.push(`${key}=${value}`);
  }

  await fs.appendFile(githubOutputPath, `${lines.join("\n")}\n`, "utf8");
}

/**
 * Executes one stage of the release publication DAG (`resolve`, `publish-github`,
 * `prepare-cnb`, `sync-cnb-asset`, or `publish-mirrors`).
 */
export async function runUpdateServerPublish({
  env = process.env,
  argv = [],
  fetchImpl = fetch,
  logger = console,
  retryDelayMs = 500,
} = {}) {
  const cli = parseCliArgs(argv);
  if (!env.GITHUB_TOKEN) {
    throw new Error("GITHUB_TOKEN is required.");
  }

  const explicitTag = (cli.tag || env.RELEASE_TAG || "").trim();
  const skipUpdateServer = cli.skipUpdateServer || env.SKIP_UPDATE_SERVER === "true";
  if (skipUpdateServer && (cli.command === "publish-github" || cli.command === "publish-mirrors")) {
    throw new Error(`'${cli.command}' cannot be used with --skip-update-server or SKIP_UPDATE_SERVER=true.`);
  }
  const githubToken = env.GITHUB_TOKEN;
  const githubRepo = (env.GITHUB_REPOSITORY || DEFAULT_GITHUB_REPOSITORY).replace(/^\/+|\/+$/g, "");
  const githubApiBase = (env.GITHUB_API_BASE_URL || DEFAULT_GITHUB_API_BASE_URL).replace(/\/+$/, "");

  const { release, parsedTag, assets } = await loadValidatedGitHubRelease({
    env,
    explicitTag,
    githubToken,
    githubRepo,
    githubApiBase,
    fetchImpl,
  });

  switch (cli.command) {
    case "resolve": {
      const tagCommit = await resolveGitHubTagCommit({
        githubApiBase,
        githubRepo,
        tagName: release.tag_name,
        githubToken,
        fetchImpl,
      });
      const assetNames = assets.map((asset) => asset.name);
      await writeGitHubOutputs(env.GITHUB_OUTPUT, {
        tag_name: release.tag_name,
        tag_commit: tagCommit,
        assets_json: JSON.stringify(assetNames),
      });

      logger.log(
        `Validated GitHub release '${release.tag_name}' (${parsedTag.channel} ${parsedTag.version}, commit ${tagCommit}, ${assetNames.length} assets).`,
      );
      return {
        command: "resolve",
        tagName: release.tag_name,
        tagCommit,
        channel: parsedTag.channel,
        version: parsedTag.version,
        assetNames,
      };
    }

    case "publish-github": {
      const metadata = buildReleaseMetadata({ release, parsedTag, assets });
      await publishMetadataToUpdateServer({ metadata, parsedTag, env, fetchImpl });

      logger.log(
        `Published ${parsedTag.channel} GitHub metadata for ${parsedTag.version} (${assets.length} assets).`,
      );
      return { command: "publish-github", metadata };
    }

    case "prepare-cnb": {
      const expectedTagCommit = isFullCommitSha(env.EXPECTED_TAG_COMMIT)
        ? env.EXPECTED_TAG_COMMIT.trim().toLowerCase()
        : await resolveGitHubTagCommit({
            githubApiBase,
            githubRepo,
            tagName: release.tag_name,
            githubToken,
            fetchImpl,
          });

      const cnbRelease = await prepareCnbRelease({
        release,
        expectedTagCommit,
        cnbToken: env.CNB_TOKEN,
        cnbRepo: env.CNB_REPO,
        apiBaseUrl: env.CNB_API_BASE_URL,
        fetchImpl,
        logger,
      });

      const releaseId = String(cnbRelease.id);
      await writeGitHubOutputs(env.GITHUB_OUTPUT, {
        cnb_release_id: releaseId,
      });

      return { command: "prepare-cnb", releaseId };
    }

    case "sync-cnb-asset": {
      const assetName = (cli.asset || env.ASSET_NAME || "").trim();
      if (!assetName) {
        throw new Error("ASSET_NAME or --asset is required for sync-cnb-asset.");
      }

      const asset = assets.find((item) => item.name === assetName);
      if (!asset) {
        throw new Error(`Asset '${assetName}' was not found in GitHub release '${release.tag_name}'.`);
      }

      const result = await syncSingleAssetToCnb({
        release,
        asset,
        cnbReleaseId: env.CNB_RELEASE_ID,
        cnbToken: env.CNB_TOKEN,
        githubToken,
        cnbRepo: env.CNB_REPO,
        apiBaseUrl: env.CNB_API_BASE_URL,
        webBaseUrl: env.CNB_WEB_BASE_URL,
        fetchImpl,
        retryDelayMs,
        logger,
      });

      return { command: "sync-cnb-asset", result };
    }

    case "publish-mirrors": {
      const verifiedMirrors = await collectVerifiedCnbMirrors({
        release,
        assets,
        cnbReleaseId: env.CNB_RELEASE_ID,
        cnbToken: env.CNB_TOKEN,
        cnbRepo: env.CNB_REPO,
        apiBaseUrl: env.CNB_API_BASE_URL,
        webBaseUrl: env.CNB_WEB_BASE_URL,
        fetchImpl,
        retryDelayMs,
        logger,
      });

      if (!release.prerelease) {
        await promoteCnbReleaseAsLatest({
          release,
          cnbReleaseId: env.CNB_RELEASE_ID,
          cnbToken: env.CNB_TOKEN,
          cnbRepo: env.CNB_REPO,
          apiBaseUrl: env.CNB_API_BASE_URL,
          fetchImpl,
          logger,
        });
      }

      const metadata = buildReleaseMetadata({
        release,
        parsedTag,
        assets,
        verifiedMirrors,
      });
      await publishMetadataToUpdateServer({ metadata, parsedTag, env, fetchImpl });

      logger.log(
        `Published ${parsedTag.channel} metadata for ${parsedTag.version} with ${verifiedMirrors.size}/${assets.length} verified CNB mirrors.`,
      );
      return {
        command: "publish-mirrors",
        metadata,
        verifiedMirrorCount: verifiedMirrors.size,
      };
    }
  }
}

function isDirectExecution() {
  if (!process.argv[1]) {
    return false;
  }

  return path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
}

if (isDirectExecution()) {
  await runUpdateServerPublish({ argv: process.argv.slice(2) });
}
