import crypto from "node:crypto";
import { openAsBlob } from "node:fs";
import fs from "node:fs/promises";
import os from "node:os";
import path from "node:path";

export const DEFAULT_CNB_REPO = "sylinko/Everywhere";
export const DEFAULT_CNB_API_BASE_URL = "https://api.cnb.cool";
export const DEFAULT_CNB_WEB_BASE_URL = "https://cnb.cool";
const DEFAULT_CNB_REQUEST_TIMEOUT_MS = 60 * 1000;
const DEFAULT_CNB_VERIFY_TIMEOUT_MS = 20 * 1000;
const DEFAULT_CNB_TRANSFER_TIMEOUT_MS = 2 * 60 * 1000;
const DEFAULT_CNB_TRANSFER_MAX_ATTEMPTS = 3;
const DEFAULT_CNB_TRANSFER_RETRY_BASE_DELAY_MS = 2 * 1000;
const VERIFY_RANGE_MAX_BYTES = 1024;

const REDIRECT_STATUS_CODES = new Set([301, 302, 303, 307, 308]);
const RETRYABLE_HTTP_STATUS_CODES = new Set([408, 429, 500, 502, 503, 504]);
const RETRYABLE_NETWORK_ERROR_CODES = new Set([
  "ECONNRESET",
  "ETIMEDOUT",
  "EPIPE",
  "ECONNREFUSED",
  "EAI_AGAIN",
  "ENOTFOUND",
  "UND_ERR_CONNECT_TIMEOUT",
  "UND_ERR_HEADERS_TIMEOUT",
  "UND_ERR_BODY_TIMEOUT",
  "UND_ERR_SOCKET",
  "UND_ERR_ABORTED",
]);
const GITHUB_AUTH_HOSTS = new Set(["github.com", "api.github.com", "uploads.github.com"]);
const FULL_COMMIT_SHA_PATTERN = /^[0-9a-f]{40}$/i;

function buildTimeoutSignal(timeoutMs) {
  return Number.isFinite(timeoutMs) && timeoutMs > 0 ? AbortSignal.timeout(timeoutMs) : undefined;
}

function createHttpError(message, status) {
  const error = new Error(message);
  error.status = status;
  return error;
}

function annotateTimeoutError(error, phaseLabel, timeoutMs) {
  if (error?.name === "TimeoutError" || error?.name === "AbortError") {
    const annotated = new Error(`${phaseLabel} timed out after ${timeoutMs}ms`, { cause: error });
    annotated.name = error.name;
    return annotated;
  }
  return error;
}

function isRetryableTransferError(error) {
  if (!error) {
    return false;
  }
  if (error.name === "TimeoutError" || error.name === "AbortError") {
    return true;
  }
  if (RETRYABLE_HTTP_STATUS_CODES.has(error.status)) {
    return true;
  }
  if (error instanceof TypeError) {
    return true;
  }
  const code = error.code ?? error.cause?.code;
  return typeof code === "string" && RETRYABLE_NETWORK_ERROR_CODES.has(code);
}

async function withTransferRetry(
  operation,
  {
    label,
    maxAttempts = DEFAULT_CNB_TRANSFER_MAX_ATTEMPTS,
    baseDelayMs = DEFAULT_CNB_TRANSFER_RETRY_BASE_DELAY_MS,
    logger = console,
  },
) {
  const attempts = Math.max(1, maxAttempts);
  for (let attempt = 1; attempt <= attempts; attempt++) {
    try {
      return await operation(attempt, attempts);
    } catch (error) {
      if (attempt >= attempts || !isRetryableTransferError(error)) {
        throw error;
      }
      const delayMs = baseDelayMs > 0
        ? Math.round(baseDelayMs * (2 ** (attempt - 1)) * (0.85 + Math.random() * 0.3))
        : 0;
      logger.warn(`${label} attempt ${attempt}/${attempts} failed (${error.message}); retrying in ${delayMs}ms...`);
      if (delayMs > 0) {
        await new Promise((resolve) => setTimeout(resolve, delayMs));
      }
    }
  }
}

function isFullCommitSha(value) {
  return typeof value === "string" && FULL_COMMIT_SHA_PATTERN.test(value.trim());
}

/**
 * Builds the canonical anonymous CNB release asset download URL expected by download-center.
 * @param {string} tagName
 * @param {string} assetName
 * @param {{ webBaseUrl?: string, cnbRepo?: string }} [options]
 * @returns {string}
 */
export function buildCnbAssetDownloadUrl(
  tagName,
  assetName,
  { webBaseUrl = DEFAULT_CNB_WEB_BASE_URL, cnbRepo = DEFAULT_CNB_REPO } = {},
) {
  const normalizedBase = webBaseUrl.replace(/\/+$/, "");
  const normalizedRepo = cnbRepo.replace(/^\/+|\/+$/g, "");
  return `${normalizedBase}/${normalizedRepo}/-/releases/download/${encodeURIComponent(tagName)}/${encodeURIComponent(assetName)}`;
}

/**
 * Parses a SHA-256 digest string such as "sha256:<64-hex>" or "<64-hex>".
 * @param {string | null | undefined} digest
 * @returns {string | null}
 */
export function parseSha256Digest(digest) {
  if (typeof digest !== "string") {
    return null;
  }

  const trimmed = digest.trim().toLowerCase();
  const hex = trimmed.startsWith("sha256:") ? trimmed.slice("sha256:".length) : trimmed;
  return /^[0-9a-f]{64}$/.test(hex) ? hex : null;
}

function assertHttpsUrl(rawUrl, contextLabel) {
  let parsed;
  try {
    parsed = new URL(rawUrl);
  } catch {
    throw new Error(`${contextLabel} is not a valid URL: ${rawUrl}`);
  }

  if (parsed.protocol !== "https:") {
    throw new Error(`${contextLabel} must use HTTPS (got ${parsed.protocol}): ${rawUrl}`);
  }

  return parsed;
}

async function cancelBodySafely(response) {
  try {
    await response?.body?.cancel?.();
  } catch {
    // Best-effort stream cleanup.
  }
}

function parseContentRange(headerValue) {
  if (typeof headerValue !== "string") {
    return null;
  }

  const match = headerValue.trim().match(/^bytes\s+(\d+)-(\d+)\/(\d+|\*)$/i);
  if (!match) {
    return null;
  }

  const start = Number(match[1]);
  const end = Number(match[2]);
  const total = match[3] === "*" ? null : Number(match[3]);
  if (
    !Number.isSafeInteger(start)
    || !Number.isSafeInteger(end)
    || start > end
    || (total !== null && !Number.isSafeInteger(total))
  ) {
    return null;
  }

  return { start, end, total };
}

async function readStreamWithLimit(body, { targetBytes, stopOnFirstNonEmpty = false }) {
  if (body?.getReader) {
    const reader = body.getReader();
    let bytesRead = 0;
    let shouldCancel = false;

    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) {
          break;
        }

        bytesRead += value?.byteLength ?? 0;
        if (stopOnFirstNonEmpty && bytesRead > 0) {
          shouldCancel = true;
          break;
        }

        if (targetBytes !== undefined && bytesRead >= targetBytes) {
          if (targetBytes === VERIFY_RANGE_MAX_BYTES) {
            shouldCancel = true;
            break;
          }
          if (bytesRead > targetBytes) {
            shouldCancel = true;
            break;
          }
        }
      }
    } finally {
      if (shouldCancel) {
        try {
          await reader.cancel();
        } catch {
          // Best-effort stream cleanup.
        }
      } else {
        try {
          reader.releaseLock();
        } catch {
          // Best-effort lock release.
        }
      }
    }

    return bytesRead;
  }

  return null;
}

/**
 * Verifies that an anonymous client (no Authorization, Cookie, or Referer)
 * can fetch the CNB download URL over HTTPS-only redirects and receive binary bytes.
 * @param {string} url
 * @param {{ expectedSize?: number, fetchImpl?: typeof fetch, maxRedirects?: number, requestTimeoutMs?: number }} [options]
 * @returns {Promise<{ ok: boolean, status?: number, finalUrl?: string, reason?: string }>}
 */
export async function verifyAnonymousCnbAssetUrl(
  url,
  {
    expectedSize,
    fetchImpl = fetch,
    maxRedirects = 5,
    requestTimeoutMs = DEFAULT_CNB_VERIFY_TIMEOUT_MS,
  } = {},
) {
  let currentUrl;
  try {
    currentUrl = assertHttpsUrl(url, "CNB asset URL").toString();
  } catch (error) {
    return { ok: false, reason: error.message };
  }

  for (let hop = 0; hop <= maxRedirects; hop++) {
    let response;
    try {
      const signal = buildTimeoutSignal(requestTimeoutMs);
      response = await fetchImpl(currentUrl, {
        method: "GET",
        headers: {
          "Range": "bytes=0-1023",
        },
        redirect: "manual",
        ...(signal ? { signal } : {}),
      });
    } catch (error) {
      return {
        ok: false,
        reason: `Request failed: ${error.message}`,
      };
    }

    if (REDIRECT_STATUS_CODES.has(response.status)) {
      const location = response.headers?.get?.("location");
      await cancelBodySafely(response);

      if (!location) {
        return { ok: false, status: response.status, reason: "Redirect response is missing Location header." };
      }

      if (hop === maxRedirects) {
        return { ok: false, status: response.status, reason: `Exceeded ${maxRedirects} redirects.` };
      }

      let nextUrl;
      try {
        const resolved = new URL(location, currentUrl).toString();
        nextUrl = assertHttpsUrl(resolved, "CNB redirect target").toString();
      } catch (error) {
        return { ok: false, status: response.status, reason: error.message };
      }

      currentUrl = nextUrl;
      continue;
    }

    const contentType = String(response.headers?.get?.("content-type") ?? "").toLowerCase();
    const contentRange = response.headers?.get?.("content-range");
    const contentLengthHeader = response.headers?.get?.("content-length");

    if (response.status !== 206 && response.status !== 200) {
      await cancelBodySafely(response);
      return {
        ok: false,
        status: response.status,
        finalUrl: currentUrl,
        reason: `Unexpected HTTP status ${response.status}.`,
      };
    }

    if (contentType.includes("text/html") || contentType.includes("application/xhtml+xml")) {
      await cancelBodySafely(response);
      return {
        ok: false,
        status: response.status,
        finalUrl: currentUrl,
        reason: `Unexpected HTML response (${contentType}) instead of binary asset.`,
      };
    }

    let parsedRange = null;
    if (response.status === 206 && contentRange) {
      parsedRange = parseContentRange(contentRange);
      if (!parsedRange) {
        await cancelBodySafely(response);
        return {
          ok: false,
          status: response.status,
          finalUrl: currentUrl,
          reason: `Malformed Content-Range header: ${contentRange}.`,
        };
      }

      if (parsedRange.start !== 0 || parsedRange.end >= VERIFY_RANGE_MAX_BYTES) {
        await cancelBodySafely(response);
        return {
          ok: false,
          status: response.status,
          finalUrl: currentUrl,
          reason: `Content-Range ${contentRange} does not start at 0 within requested 0-${VERIFY_RANGE_MAX_BYTES - 1}.`,
        };
      }

      if (typeof expectedSize === "number" && expectedSize > 0) {
        if (parsedRange.total !== null && parsedRange.total !== expectedSize) {
          await cancelBodySafely(response);
          return {
            ok: false,
            status: response.status,
            finalUrl: currentUrl,
            reason: `Content-Range total ${parsedRange.total} does not match expected size ${expectedSize}.`,
          };
        }

        if (parsedRange.end >= expectedSize) {
          await cancelBodySafely(response);
          return {
            ok: false,
            status: response.status,
            finalUrl: currentUrl,
            reason: `Content-Range end ${parsedRange.end} exceeds expected size ${expectedSize}.`,
          };
        }
      }
    } else if (
      response.status === 200
      && typeof expectedSize === "number"
      && expectedSize > 0
      && contentLengthHeader !== null
      && contentLengthHeader !== undefined
    ) {
      const actualLength = Number(contentLengthHeader);
      if (Number.isFinite(actualLength) && actualLength !== expectedSize) {
        await cancelBodySafely(response);
        return {
          ok: false,
          status: response.status,
          finalUrl: currentUrl,
          reason: `Content-Length ${actualLength} does not match expected size ${expectedSize}.`,
        };
      }
    }

    try {
      if (response.status === 206 && parsedRange) {
        const expectedRangeLength = parsedRange.end - parsedRange.start + 1;
        let bytesRead;
        if (response.body?.getReader) {
          bytesRead = await readStreamWithLimit(response.body, {
            targetBytes: expectedRangeLength <= VERIFY_RANGE_MAX_BYTES
              ? expectedRangeLength
              : VERIFY_RANGE_MAX_BYTES,
          });
        } else if (typeof response.arrayBuffer === "function") {
          const buffer = await response.arrayBuffer();
          bytesRead = buffer.byteLength;
        } else {
          bytesRead = 0;
        }

        if (expectedRangeLength <= VERIFY_RANGE_MAX_BYTES) {
          if (bytesRead !== expectedRangeLength || bytesRead <= 0) {
            return {
              ok: false,
              status: response.status,
              finalUrl: currentUrl,
              reason: `Partial CNB asset body length ${bytesRead} did not match Content-Range length ${expectedRangeLength}.`,
            };
          }
        } else if (bytesRead < VERIFY_RANGE_MAX_BYTES) {
          return {
            ok: false,
            status: response.status,
            finalUrl: currentUrl,
            reason: `CNB asset stream ended prematurely after ${bytesRead} bytes.`,
          };
        }
      } else {
        let sampleBytes;
        if (response.body?.getReader) {
          sampleBytes = await readStreamWithLimit(response.body, {
            targetBytes: VERIFY_RANGE_MAX_BYTES,
            stopOnFirstNonEmpty: true,
          });
        } else if (typeof response.arrayBuffer === "function") {
          const buffer = await response.arrayBuffer();
          sampleBytes = buffer.byteLength;
        } else {
          sampleBytes = 0;
        }

        if (sampleBytes <= 0) {
          return {
            ok: false,
            status: response.status,
            finalUrl: currentUrl,
            reason: "CNB asset response body was empty.",
          };
        }
      }
    } catch (error) {
      return {
        ok: false,
        status: response.status,
        finalUrl: currentUrl,
        reason: `Failed to read asset body sample: ${error.message}`,
      };
    }

    return { ok: true, status: response.status, finalUrl: currentUrl };
  }

  return { ok: false, reason: "Redirect loop terminated unexpectedly." };
}

function buildCnbApiHeaders(token, extra = {}) {
  return {
    "Accept": "application/vnd.cnb.api+json",
    "Authorization": `Bearer ${token}`,
    ...extra,
  };
}

async function fetchCnbTagCommit({ apiBaseUrl, cnbRepo, tagName, cnbToken, fetchImpl, requestTimeoutMs }) {
  const url = `${apiBaseUrl}/${cnbRepo}/-/git/tags/${encodeURIComponent(tagName)}`;
  const signal = buildTimeoutSignal(requestTimeoutMs);
  const response = await fetchImpl(url, {
    method: "GET",
    headers: buildCnbApiHeaders(cnbToken),
    ...(signal ? { signal } : {}),
  });

  if (response.status === 404) {
    await cancelBodySafely(response);
    return null;
  }

  if (!response.ok) {
    const text = await response.text();
    throw new Error(`CNB tag lookup failed (${response.status}): ${text}`);
  }

  const payload = await response.json();
  const candidates = [
    payload?.commit?.sha,
    payload?.target?.commit?.sha,
    payload?.target?.sha,
    payload?.target,
    payload?.sha,
  ];
  for (const candidate of candidates) {
    if (isFullCommitSha(candidate)) {
      return candidate.trim().toLowerCase();
    }
  }

  throw new Error(`CNB tag '${tagName}' response did not include a commit SHA.`);
}

async function fetchCnbReleaseByTag({ apiBaseUrl, cnbRepo, tagName, cnbToken, fetchImpl, requestTimeoutMs }) {
  const url = `${apiBaseUrl}/${cnbRepo}/-/releases/tags/${encodeURIComponent(tagName)}`;
  const signal = buildTimeoutSignal(requestTimeoutMs);
  const response = await fetchImpl(url, {
    method: "GET",
    headers: buildCnbApiHeaders(cnbToken),
    ...(signal ? { signal } : {}),
  });

  if (response.status === 404) {
    await cancelBodySafely(response);
    return null;
  }

  if (!response.ok) {
    const text = await response.text();
    throw new Error(`CNB release lookup failed (${response.status}): ${text}`);
  }

  return response.json();
}

async function createCnbRelease({
  apiBaseUrl,
  cnbRepo,
  release,
  cnbToken,
  fetchImpl,
  requestTimeoutMs,
}) {
  const url = `${apiBaseUrl}/${cnbRepo}/-/releases`;
  const payload = {
    tag_name: release.tag_name,
    name: release.name || release.tag_name,
    body: release.body ?? "",
    draft: false,
    prerelease: Boolean(release.prerelease),
    make_latest: "false",
  };

  const signal = buildTimeoutSignal(requestTimeoutMs);
  const response = await fetchImpl(url, {
    method: "POST",
    headers: buildCnbApiHeaders(cnbToken, {
      "Content-Type": "application/json",
    }),
    body: JSON.stringify(payload),
    ...(signal ? { signal } : {}),
  });

  if (!response.ok) {
    const text = await response.text();
    throw new Error(`CNB release create failed (${response.status}): ${text}`);
  }

  return response.json();
}

function isCnbAssetMatching(cnbAsset, ghAsset) {
  if (!cnbAsset || cnbAsset.name !== ghAsset.name) {
    return false;
  }

  if (
    typeof ghAsset.size === "number"
    && typeof cnbAsset.size === "number"
    && cnbAsset.size !== ghAsset.size
  ) {
    return false;
  }

  const expectedSha256 = parseSha256Digest(ghAsset.digest);
  if (expectedSha256) {
    const actualAlgo = String(cnbAsset.hash_algo ?? "").toLowerCase();
    const actualHash = String(cnbAsset.hash_value ?? "").toLowerCase();
    return actualAlgo === "sha256" && actualHash === expectedSha256;
  }

  return typeof ghAsset.size === "number" && typeof cnbAsset.size === "number";
}

async function writeAll(fileHandle, buffer) {
  let offset = 0;
  while (offset < buffer.byteLength) {
    const { bytesWritten } = await fileHandle.write(buffer, offset, buffer.byteLength - offset);
    if (!bytesWritten || bytesWritten <= 0) {
      throw new Error(`Short write to staging file: wrote ${offset} of ${buffer.byteLength} bytes.`);
    }
    offset += bytesWritten;
  }
}

async function fetchWithGitHubRedirectIsolation(
  initialUrl,
  { githubToken, fetchImpl, maxRedirects = 5, signal },
) {
  let currentUrl = assertHttpsUrl(initialUrl, "GitHub asset download URL").toString();

  for (let hop = 0; hop <= maxRedirects; hop++) {
    const parsed = new URL(currentUrl);
    const headers = GITHUB_AUTH_HOSTS.has(parsed.hostname.toLowerCase()) && githubToken
      ? {
          "Accept": "application/octet-stream",
          "Authorization": `Bearer ${githubToken}`,
          "User-Agent": "Everywhere-Release-Sync/1.0",
        }
      : {
          "Accept": "application/octet-stream",
          "User-Agent": "Everywhere-Release-Sync/1.0",
        };

    const response = await fetchImpl(currentUrl, {
      method: "GET",
      headers,
      redirect: "manual",
      ...(signal ? { signal } : {}),
    });

    if (REDIRECT_STATUS_CODES.has(response.status)) {
      const location = response.headers?.get?.("location");
      await cancelBodySafely(response);

      if (!location) {
        throw new Error(`GitHub asset download redirect (${response.status}) is missing Location header.`);
      }

      if (hop === maxRedirects) {
        throw new Error(`GitHub asset download exceeded ${maxRedirects} redirects.`);
      }

      const resolved = new URL(location, currentUrl).toString();
      currentUrl = assertHttpsUrl(resolved, "GitHub asset redirect target").toString();
      continue;
    }

    if (!response.ok) {
      const text = await response.text();
      throw createHttpError(`GitHub asset download failed (${response.status}): ${text}`, response.status);
    }

    return response;
  }

  throw new Error("GitHub asset download redirect loop terminated unexpectedly.");
}

async function downloadAssetToTempFile({
  asset,
  tempDir,
  githubToken,
  fetchImpl,
  transferTimeoutMs = DEFAULT_CNB_TRANSFER_TIMEOUT_MS,
}) {
  const downloadUrl = asset.browser_download_url || asset.url;
  if (!downloadUrl) {
    throw new Error(`GitHub asset '${asset.name}' is missing download URL.`);
  }

  const filePath = path.join(tempDir, path.basename(asset.name));
  const hash = crypto.createHash("sha256");
  let writtenBytes = 0;
  const signal = buildTimeoutSignal(transferTimeoutMs);

  try {
    const response = await fetchWithGitHubRedirectIsolation(downloadUrl, {
      githubToken,
      fetchImpl,
      signal,
    });

    const fileHandle = await fs.open(filePath, "w");
    try {
      if (response.body) {
        for await (const chunk of response.body) {
          const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
          await writeAll(fileHandle, buffer);
          hash.update(buffer);
          writtenBytes += buffer.byteLength;
        }
      } else {
        const buffer = Buffer.from(await response.arrayBuffer());
        await writeAll(fileHandle, buffer);
        hash.update(buffer);
        writtenBytes = buffer.byteLength;
      }
    } finally {
      await fileHandle.close();
    }

    if (typeof asset.size === "number" && asset.size > 0 && writtenBytes !== asset.size) {
      throw new Error(
        `Downloaded size mismatch for '${asset.name}': expected ${asset.size} bytes, got ${writtenBytes} bytes.`,
      );
    }

    const expectedSha256 = parseSha256Digest(asset.digest);
    const actualSha256 = hash.digest("hex");
    if (expectedSha256 && actualSha256 !== expectedSha256) {
      throw new Error(
        `Downloaded SHA-256 mismatch for '${asset.name}': expected ${expectedSha256}, got ${actualSha256}.`,
      );
    }

    return { filePath, size: writtenBytes, sha256: actualSha256 };
  } catch (error) {
    await fs.rm(filePath, { force: true }).catch(() => {});
    throw annotateTimeoutError(error, `GitHub download for '${asset.name}'`, transferTimeoutMs);
  }
}

async function uploadFileToCnbRelease({
  apiBaseUrl,
  cnbRepo,
  cnbReleaseId,
  asset,
  filePath,
  size,
  cnbToken,
  fetchImpl,
  requestTimeoutMs = DEFAULT_CNB_REQUEST_TIMEOUT_MS,
  transferTimeoutMs = DEFAULT_CNB_TRANSFER_TIMEOUT_MS,
  logger = console,
}) {
  const uploadUrlEndpoint = `${apiBaseUrl}/${cnbRepo}/-/releases/${encodeURIComponent(cnbReleaseId)}/asset-upload-url`;
  const initSignal = buildTimeoutSignal(requestTimeoutMs);
  let initResponse;
  try {
    initResponse = await fetchImpl(uploadUrlEndpoint, {
      method: "POST",
      headers: buildCnbApiHeaders(cnbToken, {
        "Content-Type": "application/json",
      }),
      body: JSON.stringify({
        asset_name: asset.name,
        size,
        overwrite: true,
        ttl: 0,
      }),
      ...(initSignal ? { signal: initSignal } : {}),
    });
  } catch (error) {
    throw annotateTimeoutError(error, `CNB asset-upload-url for '${asset.name}'`, requestTimeoutMs);
  }

  if (!initResponse.ok) {
    const text = await initResponse.text();
    throw createHttpError(`CNB asset-upload-url failed (${initResponse.status}): ${text}`, initResponse.status);
  }

  const { upload_url: uploadUrl, verify_url: verifyUrl } = await initResponse.json();
  if (!uploadUrl || !verifyUrl) {
    throw new Error("CNB asset-upload-url response is missing upload_url or verify_url.");
  }

  // Upload bytes directly to the signed COS URL without forwarding the CNB bearer token.
  const fileBlob = await openAsBlob(filePath, {
    type: asset.content_type || "application/octet-stream",
  });
  const putStartMs = Date.now();
  const putSignal = buildTimeoutSignal(transferTimeoutMs);
  let putResponse;
  try {
    putResponse = await fetchImpl(uploadUrl, {
      method: "PUT",
      headers: {
        "Content-Type": asset.content_type || "application/octet-stream",
        "Content-Length": String(size),
      },
      body: fileBlob,
      ...(putSignal ? { signal: putSignal } : {}),
    });
  } catch (error) {
    throw annotateTimeoutError(error, `CNB COS PUT upload for '${asset.name}'`, transferTimeoutMs);
  }

  if (!putResponse.ok) {
    const text = await putResponse.text();
    throw createHttpError(`CNB COS PUT upload failed (${putResponse.status}): ${text}`, putResponse.status);
  }
  await cancelBodySafely(putResponse);
  const putMs = Date.now() - putStartMs;

  const resolvedVerifyUrl = new URL(verifyUrl, apiBaseUrl);
  resolvedVerifyUrl.searchParams.set("ttl", "0");

  const verifyStartMs = Date.now();
  const verifySignal = buildTimeoutSignal(requestTimeoutMs);
  let verifyResponse;
  try {
    verifyResponse = await fetchImpl(resolvedVerifyUrl.toString(), {
      method: "POST",
      headers: buildCnbApiHeaders(cnbToken),
      ...(verifySignal ? { signal: verifySignal } : {}),
    });
  } catch (error) {
    throw annotateTimeoutError(error, `CNB asset verify for '${asset.name}'`, requestTimeoutMs);
  }

  if (!verifyResponse.ok) {
    const text = await verifyResponse.text();
    throw createHttpError(`CNB asset verify failed (${verifyResponse.status}): ${text}`, verifyResponse.status);
  }
  await cancelBodySafely(verifyResponse);
  const verifyMs = Date.now() - verifyStartMs;
  logger.log(
    `Uploaded '${asset.name}' to CNB COS in ${(putMs / 1000).toFixed(1)}s (verify ${(verifyMs / 1000).toFixed(1)}s).`,
  );
}

async function verifyCnbAssetWithRetry(
  url,
  { expectedSize, fetchImpl, retryDelayMs = 500, requestTimeoutMs = DEFAULT_CNB_VERIFY_TIMEOUT_MS },
) {
  const firstAttempt = await verifyAnonymousCnbAssetUrl(url, {
    expectedSize,
    fetchImpl,
    requestTimeoutMs,
  });
  if (firstAttempt.ok) {
    return firstAttempt;
  }

  if (retryDelayMs > 0) {
    await new Promise((resolve) => setTimeout(resolve, retryDelayMs));
  }

  return verifyAnonymousCnbAssetUrl(url, {
    expectedSize,
    fetchImpl,
    requestTimeoutMs,
  });
}

function normalizeCnbOptions({
  cnbToken = process.env.CNB_TOKEN,
  cnbRepo = process.env.CNB_REPO || DEFAULT_CNB_REPO,
  apiBaseUrl = process.env.CNB_API_BASE_URL || DEFAULT_CNB_API_BASE_URL,
  webBaseUrl = process.env.CNB_WEB_BASE_URL || DEFAULT_CNB_WEB_BASE_URL,
}) {
  const trimmedToken = typeof cnbToken === "string" ? cnbToken.trim() : "";
  if (!trimmedToken) {
    throw new Error("CNB_TOKEN is required.");
  }

  return {
    cnbToken: trimmedToken,
    normalizedRepo: cnbRepo.replace(/^\/+|\/+$/g, ""),
    normalizedApiBase: apiBaseUrl.replace(/\/+$/, ""),
    normalizedWebBase: webBaseUrl.replace(/\/+$/, ""),
  };
}

/**
 * Verifies the synced CNB tag commit matches GitHub and gets or creates the target CNB Release.
 * @param {{
 *   release: { tag_name: string, name?: string, body?: string, prerelease?: boolean },
 *   expectedTagCommit: string,
 *   cnbToken?: string,
 *   cnbRepo?: string,
 *   apiBaseUrl?: string,
 *   fetchImpl?: typeof fetch,
 *   requestTimeoutMs?: number,
 *   logger?: Pick<Console, "log" | "warn">,
 * }} params
 */
export async function prepareCnbRelease({
  release,
  expectedTagCommit,
  cnbToken = process.env.CNB_TOKEN,
  cnbRepo = process.env.CNB_REPO || DEFAULT_CNB_REPO,
  apiBaseUrl = process.env.CNB_API_BASE_URL || DEFAULT_CNB_API_BASE_URL,
  fetchImpl = fetch,
  requestTimeoutMs = DEFAULT_CNB_REQUEST_TIMEOUT_MS,
  logger = console,
}) {
  const { cnbToken: token, normalizedRepo, normalizedApiBase } = normalizeCnbOptions({
    cnbToken,
    cnbRepo,
    apiBaseUrl,
  });

  if (!isFullCommitSha(expectedTagCommit)) {
    throw new Error(
      `Missing or invalid GitHub tag commit SHA for '${release.tag_name}'; refusing unverified CNB release creation.`,
    );
  }

  const expectedSha = expectedTagCommit.trim().toLowerCase();
  const resolvedCnbTagCommit = await fetchCnbTagCommit({
    apiBaseUrl: normalizedApiBase,
    cnbRepo: normalizedRepo,
    tagName: release.tag_name,
    cnbToken: token,
    fetchImpl,
    requestTimeoutMs,
  });

  if (!resolvedCnbTagCommit) {
    throw new Error(`CNB tag '${release.tag_name}' does not exist; refusing to create a release from a branch.`);
  }

  if (resolvedCnbTagCommit !== expectedSha) {
    throw new Error(
      `CNB tag '${release.tag_name}' points to ${resolvedCnbTagCommit}, expected GitHub commit ${expectedSha}.`,
    );
  }

  let cnbRelease = await fetchCnbReleaseByTag({
    apiBaseUrl: normalizedApiBase,
    cnbRepo: normalizedRepo,
    tagName: release.tag_name,
    cnbToken: token,
    fetchImpl,
    requestTimeoutMs,
  });

  if (!cnbRelease) {
    cnbRelease = await createCnbRelease({
      apiBaseUrl: normalizedApiBase,
      cnbRepo: normalizedRepo,
      release,
      cnbToken: token,
      fetchImpl,
      requestTimeoutMs,
    });
    logger.log(`Created CNB release '${release.tag_name}' (id: ${cnbRelease.id}, commit: ${expectedSha}).`);
  } else {
    logger.log(`Using existing CNB release '${release.tag_name}' (id: ${cnbRelease.id}, commit: ${expectedSha}).`);
  }

  if (!cnbRelease?.id) {
    throw new Error(`CNB release '${release.tag_name}' response is missing id.`);
  }

  return cnbRelease;
}

/**
 * Promotes a verified CNB Release to latest.
 * @param {{
 *   release: { tag_name: string },
 *   cnbReleaseId?: string,
 *   cnbToken?: string,
 *   cnbRepo?: string,
 *   apiBaseUrl?: string,
 *   fetchImpl?: typeof fetch,
 *   requestTimeoutMs?: number,
 *   logger?: Pick<Console, "log" | "warn">,
 * }} params
 * @returns {Promise<{ releaseId: string }>}
 */
export async function promoteCnbReleaseAsLatest({
  release,
  cnbReleaseId,
  cnbToken = process.env.CNB_TOKEN,
  cnbRepo = process.env.CNB_REPO || DEFAULT_CNB_REPO,
  apiBaseUrl = process.env.CNB_API_BASE_URL || DEFAULT_CNB_API_BASE_URL,
  fetchImpl = fetch,
  requestTimeoutMs = DEFAULT_CNB_REQUEST_TIMEOUT_MS,
  logger = console,
}) {
  const { cnbToken: token, normalizedRepo, normalizedApiBase } = normalizeCnbOptions({
    cnbToken,
    cnbRepo,
    apiBaseUrl,
  });

  let targetReleaseId = cnbReleaseId ? String(cnbReleaseId) : "";
  if (!targetReleaseId) {
    const cnbRelease = await fetchCnbReleaseByTag({
      apiBaseUrl: normalizedApiBase,
      cnbRepo: normalizedRepo,
      tagName: release.tag_name,
      cnbToken: token,
      fetchImpl,
      requestTimeoutMs,
    });
    if (!cnbRelease?.id) {
      throw new Error(`CNB release '${release.tag_name}' was not found; cannot promote as latest.`);
    }
    targetReleaseId = String(cnbRelease.id);
  }

  const url = `${normalizedApiBase}/${normalizedRepo}/-/releases/${encodeURIComponent(targetReleaseId)}`;
  const signal = buildTimeoutSignal(requestTimeoutMs);
  const response = await fetchImpl(url, {
    method: "PATCH",
    headers: buildCnbApiHeaders(token, {
      "Content-Type": "application/json",
    }),
    body: JSON.stringify({ make_latest: "true" }),
    ...(signal ? { signal } : {}),
  });

  if (!response.ok) {
    const text = await response.text();
    throw new Error(`CNB release promote failed (${response.status}): ${text}`);
  }
  await cancelBodySafely(response);

  logger.log(`Promoted CNB release '${release.tag_name}' (id: ${targetReleaseId}) as latest.`);
  return { releaseId: targetReleaseId };
}

/**
 * Mirrors a single GitHub release asset to an existing CNB Release and verifies anonymous HTTPS access.
 * @param {{
 *   release: { tag_name: string },
 *   asset: { name: string, size?: number, digest?: string, content_type?: string, browser_download_url?: string, url?: string },
 *   cnbReleaseId?: string,
 *   cnbToken?: string,
 *   githubToken?: string,
 *   cnbRepo?: string,
 *   apiBaseUrl?: string,
 *   webBaseUrl?: string,
 *   fetchImpl?: typeof fetch,
 *   retryDelayMs?: number,
 *   requestTimeoutMs?: number,
 *   transferTimeoutMs?: number,
 *   transferMaxAttempts?: number,
 *   transferRetryDelayMs?: number,
 *   logger?: Pick<Console, "log" | "warn">,
 * }} params
 * @returns {Promise<{ name: string, status: "uploaded" | "skipped-existing", mirrorUrl: string }>}
 */
export async function syncSingleAssetToCnb({
  release,
  asset,
  cnbReleaseId,
  cnbToken = process.env.CNB_TOKEN,
  githubToken = process.env.GITHUB_TOKEN,
  cnbRepo = process.env.CNB_REPO || DEFAULT_CNB_REPO,
  apiBaseUrl = process.env.CNB_API_BASE_URL || DEFAULT_CNB_API_BASE_URL,
  webBaseUrl = process.env.CNB_WEB_BASE_URL || DEFAULT_CNB_WEB_BASE_URL,
  fetchImpl = fetch,
  retryDelayMs = 500,
  requestTimeoutMs = DEFAULT_CNB_REQUEST_TIMEOUT_MS,
  transferTimeoutMs = DEFAULT_CNB_TRANSFER_TIMEOUT_MS,
  transferMaxAttempts = DEFAULT_CNB_TRANSFER_MAX_ATTEMPTS,
  transferRetryDelayMs = DEFAULT_CNB_TRANSFER_RETRY_BASE_DELAY_MS,
  logger = console,
}) {
  const { cnbToken: token, normalizedRepo, normalizedApiBase, normalizedWebBase } = normalizeCnbOptions({
    cnbToken,
    cnbRepo,
    apiBaseUrl,
    webBaseUrl,
  });

  const cnbRelease = await fetchCnbReleaseByTag({
    apiBaseUrl: normalizedApiBase,
    cnbRepo: normalizedRepo,
    tagName: release.tag_name,
    cnbToken: token,
    fetchImpl,
    requestTimeoutMs,
  });

  if (!cnbRelease) {
    throw new Error(`CNB release '${release.tag_name}' was not found; run prepare-cnb first.`);
  }

  if (cnbReleaseId && String(cnbRelease.id) !== String(cnbReleaseId)) {
    throw new Error(
      `CNB release '${release.tag_name}' resolved to id '${cnbRelease.id}', expected '${cnbReleaseId}'.`,
    );
  }

  const expectedMirrorUrl = buildCnbAssetDownloadUrl(release.tag_name, asset.name, {
    webBaseUrl: normalizedWebBase,
    cnbRepo: normalizedRepo,
  });

  const existingAsset = Array.isArray(cnbRelease.assets)
    ? cnbRelease.assets.find((item) => item?.name === asset.name)
    : undefined;

  if (existingAsset && isCnbAssetMatching(existingAsset, asset)) {
    const existingVerification = await verifyCnbAssetWithRetry(expectedMirrorUrl, {
      expectedSize: asset.size,
      fetchImpl,
      retryDelayMs,
      requestTimeoutMs,
    });
    if (existingVerification.ok) {
      logger.log(`CNB mirror asset already up-to-date and verified: ${asset.name}`);
      return {
        name: asset.name,
        status: "skipped-existing",
        mirrorUrl: expectedMirrorUrl,
      };
    }

    logger.warn(
      `Existing CNB asset '${asset.name}' failed anonymous check (${existingVerification.reason}); re-uploading.`,
    );
  }

  const tempDir = await fs.mkdtemp(path.join(os.tmpdir(), "cnb-release-sync-"));
  try {
    const downloadStartMs = Date.now();
    const downloaded = await withTransferRetry(
      () => downloadAssetToTempFile({
        asset,
        tempDir,
        githubToken,
        fetchImpl,
        transferTimeoutMs,
      }),
      {
        label: `GitHub download for '${asset.name}'`,
        maxAttempts: transferMaxAttempts,
        baseDelayMs: transferRetryDelayMs,
        logger,
      },
    );
    logger.log(
      `Downloaded '${asset.name}' (${downloaded.size} bytes) from GitHub in ${((Date.now() - downloadStartMs) / 1000).toFixed(1)}s.`,
    );

    await withTransferRetry(
      (attempt, totalAttempts) => {
        logger.log(
          `Uploading '${asset.name}' (${downloaded.size} bytes) to CNB (attempt ${attempt}/${totalAttempts})...`,
        );
        return uploadFileToCnbRelease({
          apiBaseUrl: normalizedApiBase,
          cnbRepo: normalizedRepo,
          cnbReleaseId: cnbRelease.id,
          asset,
          filePath: downloaded.filePath,
          size: downloaded.size,
          cnbToken: token,
          fetchImpl,
          requestTimeoutMs,
          transferTimeoutMs,
          logger,
        });
      },
      {
        label: `CNB upload for '${asset.name}'`,
        maxAttempts: transferMaxAttempts,
        baseDelayMs: transferRetryDelayMs,
        logger,
      },
    );

    try {
      await fs.rm(downloaded.filePath, { force: true });
    } catch (cleanupError) {
      logger.warn(`Failed to remove staged file '${downloaded.filePath}': ${cleanupError.message}`);
    }

    const verifyStartMs = Date.now();
    const verification = await verifyCnbAssetWithRetry(expectedMirrorUrl, {
      expectedSize: downloaded.size,
      fetchImpl,
      retryDelayMs,
      requestTimeoutMs,
    });
    if (!verification.ok) {
      throw new Error(`Anonymous CNB mirror verification failed for '${asset.name}': ${verification.reason}`);
    }

    logger.log(
      `Uploaded and verified CNB mirror asset: ${asset.name} (anonymous check ${((Date.now() - verifyStartMs) / 1000).toFixed(1)}s).`,
    );
    return {
      name: asset.name,
      status: "uploaded",
      mirrorUrl: expectedMirrorUrl,
    };
  } finally {
    try {
      await fs.rm(tempDir, { recursive: true, force: true });
    } catch (cleanupError) {
      logger.warn(`Failed to remove CNB staging directory '${tempDir}': ${cleanupError.message}`);
    }
  }
}

/**
 * Verifies every expected release asset exists on the CNB Release with matching metadata
 * and is anonymously downloadable, returning a name -> URL map.
 * @param {{
 *   release: { tag_name: string },
 *   assets: Array<{ name: string, size?: number, digest?: string }>,
 *   cnbReleaseId?: string,
 *   cnbToken?: string,
 *   cnbRepo?: string,
 *   apiBaseUrl?: string,
 *   webBaseUrl?: string,
 *   fetchImpl?: typeof fetch,
 *   retryDelayMs?: number,
 *   requestTimeoutMs?: number,
 *   logger?: Pick<Console, "log" | "warn">,
 * }} params
 * @returns {Promise<Map<string, string>>}
 */
export async function collectVerifiedCnbMirrors({
  release,
  assets,
  cnbReleaseId,
  cnbToken = process.env.CNB_TOKEN,
  cnbRepo = process.env.CNB_REPO || DEFAULT_CNB_REPO,
  apiBaseUrl = process.env.CNB_API_BASE_URL || DEFAULT_CNB_API_BASE_URL,
  webBaseUrl = process.env.CNB_WEB_BASE_URL || DEFAULT_CNB_WEB_BASE_URL,
  fetchImpl = fetch,
  retryDelayMs = 500,
  requestTimeoutMs = DEFAULT_CNB_REQUEST_TIMEOUT_MS,
  logger = console,
}) {
  const { cnbToken: token, normalizedRepo, normalizedApiBase, normalizedWebBase } = normalizeCnbOptions({
    cnbToken,
    cnbRepo,
    apiBaseUrl,
    webBaseUrl,
  });

  const cnbRelease = await fetchCnbReleaseByTag({
    apiBaseUrl: normalizedApiBase,
    cnbRepo: normalizedRepo,
    tagName: release.tag_name,
    cnbToken: token,
    fetchImpl,
    requestTimeoutMs,
  });

  if (!cnbRelease) {
    throw new Error(`CNB release '${release.tag_name}' was not found.`);
  }

  if (cnbReleaseId && String(cnbRelease.id) !== String(cnbReleaseId)) {
    throw new Error(
      `CNB release '${release.tag_name}' resolved to id '${cnbRelease.id}', expected '${cnbReleaseId}'.`,
    );
  }

  const cnbAssetsByName = new Map(
    Array.isArray(cnbRelease.assets)
      ? cnbRelease.assets.filter((item) => item?.name).map((item) => [item.name, item])
      : [],
  );

  const checks = await Promise.all(
    assets.map(async (asset) => {
      const cnbAsset = cnbAssetsByName.get(asset.name);
      if (!cnbAsset) {
        return { name: asset.name, ok: false, reason: "missing from CNB release" };
      }

      if (!isCnbAssetMatching(cnbAsset, asset)) {
        return { name: asset.name, ok: false, reason: "CNB asset size or SHA-256 mismatch" };
      }

      const expectedMirrorUrl = buildCnbAssetDownloadUrl(release.tag_name, asset.name, {
        webBaseUrl: normalizedWebBase,
        cnbRepo: normalizedRepo,
      });

      const verification = await verifyCnbAssetWithRetry(expectedMirrorUrl, {
        expectedSize: asset.size,
        fetchImpl,
        retryDelayMs,
        requestTimeoutMs,
      });
      if (!verification.ok) {
        return { name: asset.name, ok: false, reason: verification.reason };
      }

      return { name: asset.name, ok: true, mirrorUrl: expectedMirrorUrl };
    }),
  );

  const failures = checks.filter((item) => !item.ok);
  if (failures.length > 0) {
    const summary = failures.map((item) => `${item.name} (${item.reason})`).join(", ");
    throw new Error(`CNB mirror verification failed for '${release.tag_name}': ${summary}.`);
  }

  const verifiedMirrors = new Map();
  for (const item of checks) {
    verifiedMirrors.set(item.name, item.mirrorUrl);
  }

  logger.log(`Verified ${verifiedMirrors.size}/${assets.length} CNB mirror asset(s) for '${release.tag_name}'.`);
  return verifiedMirrors;
}
