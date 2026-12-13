import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
from pathlib import Path
import re
import sys
import threading
import xml.etree.ElementTree as ET
from xml.dom import minidom

try:
    import defusedxml.ElementTree as SafeET
    from defusedxml.common import DefusedXmlException
except ModuleNotFoundError:
    # Local --dry-run / unit checks work with stdlib XML when defusedxml is absent.
    SafeET = ET  # type: ignore[assignment]
    DefusedXmlException = ET.ParseError  # type: ignore[assignment]

from catalog import (
    CORE_I18N,
    ENGLISH_NAME,
    PLACEHOLDER,
    ROOT,
    SOURCE_NAME,
    expected_locales,
    locale_files,
    project_directories,
)


COPY_PREFIXES = ("LocaleName_", "SettingsSelectionItem_Common_Language_")
DEFAULT_MODEL_ID = "gemini-4-hydrogen"
DEFAULT_THINKING_LEVEL = "medium"
THINKING_LEVELS = ("minimal", "low", "medium", "high", "xhigh")
GLOSSARY_PATH = Path(__file__).resolve().with_name("glossary.json")

# Static schema keeps the token-masking grammar small and preserves Gemini prompt prefix caching.
RESPONSE_JSON_SCHEMA = {
    "type": "object",
    "properties": {
        "translations": {
            "type": "array",
            "items": {
                "type": "object",
                "properties": {
                    "key": {"type": "string"},
                    "value": {"type": "string"},
                },
                "required": ["key", "value"],
                "additionalProperties": False,
            },
        }
    },
    "required": ["translations"],
    "additionalProperties": False,
}

_PRINT_LOCK = threading.Lock()


def log(message: str) -> None:
    with _PRINT_LOCK:
        print(message, flush=True)


def load_glossary(path: Path = GLOSSARY_PATH) -> dict:
    with path.open(encoding="utf-8") as stream:
        return json.load(stream)


def read_resx(path: Path) -> ET.Element:
    try:
        root = SafeET.parse(path).getroot()
    except (ET.ParseError, DefusedXmlException) as error:
        raise ValueError(f"{path}: {error}") from error
    if root.tag != "root":
        raise ValueError(f"{path}: expected a RESX <root> element")
    return root


def read_values(root: ET.Element, path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    for entry in root.findall("data"):
        key = entry.get("name")
        value = entry.find("value")
        if not key or value is None or key in values:
            raise ValueError(f"{path}: missing name/value or duplicate RESX key {key!r}")
        values[key] = value.text or ""
    return values


def language_name(directory: Path, filename: str) -> str:
    path = directory / filename
    if not path.exists():
        path = CORE_I18N / filename
    if path.exists():
        with path.open(encoding="utf-8-sig") as stream:
            match = re.search(r"<!--\s*(.+?)\s*-->", stream.read(256))
        if match:
            return match[1]
    return "English" if filename == ENGLISH_NAME else filename.removeprefix("Strings.").removesuffix(".resx")


def write_resx(path: Path, source: ET.Element, values: dict[str, str], language: str) -> None:
    root = ET.Element("root")
    for header in source.findall("resheader"):
        node = ET.SubElement(root, "resheader", header.attrib)
        ET.SubElement(node, "value").text = header.findtext("value")
    for key, value in values.items():
        node = ET.SubElement(root, "data", {"name": key, "xml:space": "preserve"})
        ET.SubElement(node, "value").text = value

    # Match the existing RESX writer's escaping and indentation.
    document = minidom.parseString(ET.tostring(root, encoding="utf-8"))
    document.insertBefore(document.createComment(f" {language} "), document.documentElement)
    path.write_bytes(document.toprettyxml(indent="    ", encoding="utf-8"))


def semantic_batches(keys: list[str], size: int) -> list[list[str]]:
    """Group keys by UI prefix so sibling strings stay in the same request."""
    if not keys:
        return []
    groups: list[list[str]] = []
    current_group: list[str] = []
    current_prefix: str | None = None
    for key in keys:
        prefix = key.split("_", 1)[0]
        if current_prefix is not None and prefix != current_prefix:
            groups.append(current_group)
            current_group = []
        current_prefix = prefix
        current_group.append(key)
    if current_group:
        groups.append(current_group)

    # Split oversized single-prefix groups by secondary prefix before hard-slicing.
    normalized_groups: list[list[str]] = []
    for group in groups:
        if len(group) <= size:
            normalized_groups.append(group)
            continue
        sub_prefix: str | None = None
        sub_group: list[str] = []
        for key in group:
            parts = key.split("_", 2)
            secondary = "_".join(parts[:2])
            if sub_prefix is not None and secondary != sub_prefix:
                for start in range(0, len(sub_group), size):
                    normalized_groups.append(sub_group[start:start + size])
                sub_group = []
            sub_prefix = secondary
            sub_group.append(key)
        if sub_group:
            for start in range(0, len(sub_group), size):
                normalized_groups.append(sub_group[start:start + size])

    result: list[list[str]] = []
    current_batch: list[str] = []
    for group in normalized_groups:
        if current_batch and len(current_batch) + len(group) > size:
            result.append(current_batch)
            current_batch = []
        current_batch.extend(group)
    if current_batch:
        result.append(current_batch)

    if len(result) > 1 and len(result[-1]) < min(10, max(2, size // 5)):
        tail = result.pop()
        result[-1].extend(tail)
    return result


def build_system_instruction(glossary: dict) -> str:
    """Build an immutable system instruction shared across all requests for prefix cache hits."""
    intro = "\n".join(f"- {line}" for line in glossary.get("software_context", []))
    dnt = ", ".join(glossary.get("do_not_translate", []))
    key_conventions = "\n".join(
        f"- {suffix}: {rule}" for suffix, rule in glossary.get("ui_key_conventions", {}).items()
    )
    terminology_json = json.dumps(glossary.get("terminology", {}), ensure_ascii=False, indent=2)
    return f"""You are a senior software localization specialist and native copywriter for the "Everywhere" application.

Software Context:
{intro}

Do Not Translate (keep exact spelling and casing):
{dnt}

UI Key Naming Conventions:
{key_conventions}

Core Terminology Glossary:
{terminology_json}

Workflow & Quality Bar (apply internally before emitting JSON):
1. Understand context from both the Simplified Chinese source ("zh-hans"), the English reference ("en", when provided), the key's UI role suffix, and the existing reference translations.
2. Draft natural, idiomatic, native-quality software UI copy matching the target locale's regional vocabulary, formality register, punctuation, and conciseness.
3. Self-critique for consistency with sibling keys, terminology alignment, natural flow ("信达雅"), and exact preservation of:
   - All .NET format placeholders ({{0}}, {{1:N0}}, {{0,10}}, escaped braces {{{{ }}}}, or named tokens like {{Token}})
   - Exact line break intent (\\n / \\n\\n) and intentional leading/trailing spacing
   - Language names or non-translatable brand tokens
4. Return ONLY valid JSON matching the required schema: {{"translations": [{{"key": "...", "value": "..."}}]}} with one entry per requested key in the same order."""


def build_shared_corpus_text(
    sources_by_dir: dict[str, dict[str, str]],
    english_by_dir: dict[str, dict[str, str]] | None,
) -> str:
    """Build the repo-wide source corpus placed first in user contents for implicit/explicit caching."""
    corpus: dict[str, dict[str, str]] = {}
    for rel_dir in sorted(sources_by_dir):
        zh_values = sources_by_dir[rel_dir]
        en_values = english_by_dir.get(rel_dir, {}) if english_by_dir else {}
        for key, zh_val in zh_values.items():
            if not zh_val or key.startswith(COPY_PREFIXES):
                continue
            entry: dict[str, str] = {"zh-hans": zh_val}
            if english_by_dir is not None and key in en_values:
                entry["en"] = en_values[key]
            corpus[key] = entry
    label = (
        "Reference Source Corpus (Simplified Chinese + English across all projects):"
        if english_by_dir is not None
        else "Reference Source Corpus (Simplified Chinese across all projects):"
    )
    return f"{label}\n{json.dumps(corpus, ensure_ascii=False, separators=(',', ':'))}"


def build_locale_prompt(
    filename: str,
    language: str,
    glossary: dict,
    memory: dict[str, str],
    batch_items: list[dict[str, str]],
) -> str:
    style_guide = glossary.get("locale_guidelines", {}).get(
        filename,
        f"Translate into natural, native-quality {language} suitable for a modern desktop application UI.",
    )
    memory_json = json.dumps(memory, ensure_ascii=False, separators=(",", ":"))
    batch_json = json.dumps(batch_items, ensure_ascii=False, indent=2)
    return f"""Target Locale File: {filename}
Target Language: {language}

Locale Style Guide:
{style_guide}

Existing Target Locale Translation Memory (keep terminology, tone, register, and sibling formatting consistent with these; DO NOT re-emit them unless listed in Items to Translate):
{memory_json}

Items to Translate ({len(batch_items)} keys; return exactly these keys in translations):
{batch_json}"""


def parse_and_validate_translations(raw_text: str, batch_originals: dict[str, str]) -> dict[str, str]:
    text = (raw_text or "").strip()
    fence = re.fullmatch(r"```(?:json)?\s*(.*?)\s*```", text, re.DOTALL)
    if fence:
        text = fence[1]

    data = json.loads(text)
    if not isinstance(data, dict) or not isinstance(data.get("translations"), list):
        raise ValueError("Expected JSON object with a 'translations' array")

    translations: dict[str, str] = {}
    duplicates: list[str] = []
    for item in data["translations"]:
        if not isinstance(item, dict):
            raise ValueError("Each translation item must be a JSON object")
        key = item.get("key")
        value = item.get("value")
        if not isinstance(key, str) or not isinstance(value, str):
            raise ValueError(f"Invalid translation item types: {item!r}")
        if key in translations:
            duplicates.append(key)
            continue
        translations[key] = value

    if duplicates:
        raise ValueError(f"Duplicate keys in model output: {sorted(set(duplicates))}")

    if translations.keys() != batch_originals.keys():
        missing = sorted(batch_originals.keys() - translations.keys())
        extra = sorted(translations.keys() - batch_originals.keys())
        raise ValueError(f"Translation keys do not match batch: missing={missing}, extra={extra}")

    errors: list[str] = []
    for key, original in batch_originals.items():
        value = translations[key]
        if original.strip() and not value.strip():
            errors.append(f"{key}: expected a non-empty translation")
            continue
        expected_placeholders = Counter(PLACEHOLDER.findall(original))
        actual_placeholders = Counter(PLACEHOLDER.findall(value))
        if expected_placeholders != actual_placeholders:
            errors.append(
                f"{key}: placeholder mismatch (expected {dict(expected_placeholders)}, got {dict(actual_placeholders)})"
            )
    if errors:
        raise ValueError("; ".join(errors))

    return translations


def _extract_finish_reason(response) -> str:
    candidates = getattr(response, "candidates", None) or []
    if not candidates:
        return "NO_CANDIDATES"
    reason = getattr(candidates[0], "finish_reason", None)
    if reason is None:
        return "UNKNOWN"
    return getattr(reason, "value", None) or getattr(reason, "name", None) or str(reason)


def _format_usage(response) -> str:
    usage = getattr(response, "usage_metadata", None)
    if not usage:
        return ""
    parts = []
    for attr, label in (
        ("prompt_token_count", "prompt"),
        ("cached_content_token_count", "cached"),
        ("thoughts_token_count", "thoughts"),
        ("candidates_token_count", "output"),
    ):
        val = getattr(usage, attr, None)
        if val is not None:
            parts.append(f"{label}={val}")
    return f" [{', '.join(parts)}]" if parts else ""


def build_client(api_key: str, base_url: str | None, timeout_seconds: int, max_retries: int):
    from google import genai
    from google.genai import types

    http_kwargs: dict = {
        "timeout": timeout_seconds * 1000,
        "retry_options": types.HttpRetryOptions(attempts=max(1, max_retries + 1)),
    }
    if base_url:
        http_kwargs["base_url"] = base_url
    return genai.Client(api_key=api_key, http_options=types.HttpOptions(**http_kwargs))


def _generate_json(
    client,
    model_id: str,
    thinking_level: str,
    max_output_tokens: int,
    system_instruction: str,
    contents: list | str,
    cached_content_name: str | None = None,
):
    from google.genai import types

    config_kwargs: dict = {
        "thinking_config": types.ThinkingConfig(thinking_level=thinking_level),
        "max_output_tokens": max_output_tokens,
        "response_mime_type": "application/json",
        "response_json_schema": RESPONSE_JSON_SCHEMA,
    }
    if cached_content_name:
        config_kwargs["cached_content"] = cached_content_name
    else:
        config_kwargs["system_instruction"] = system_instruction

    return client.models.generate_content(
        model=model_id,
        contents=contents,
        config=types.GenerateContentConfig(**config_kwargs),
    )


def translate_batch(
    client,
    args: argparse.Namespace,
    system_instruction: str,
    shared_corpus_text: str,
    filename: str,
    language: str,
    glossary: dict,
    memory: dict[str, str],
    batch_items: list[dict[str, str]],
    cached_content_name: str | None = None,
    log_label: str = "",
) -> dict[str, str]:
    batch_originals = {item["key"]: item["zh-hans"] for item in batch_items}
    locale_prompt = build_locale_prompt(filename, language, glossary, memory, batch_items)
    contents: list[str] = (
        [locale_prompt]
        if cached_content_name
        else [shared_corpus_text, locale_prompt]
    )

    last_error: Exception | None = None
    last_raw_text = ""

    for attempt in range(args.repair_retries + 1):
        request_contents = list(contents)
        if attempt > 0:
            repair_note = (
                f"Your previous JSON response failed validation: {last_error}\n"
                f"Previous output:\n{last_raw_text}\n\n"
                "Please fix ALL errors above and return the complete valid JSON object with every requested key "
                "and exact placeholders preserved."
            )
            request_contents.append(repair_note)

        response = _generate_json(
            client=client,
            model_id=args.model_id,
            thinking_level=args.thinking_level,
            max_output_tokens=args.max_output_tokens,
            system_instruction=system_instruction,
            contents=request_contents,
            cached_content_name=cached_content_name,
        )
        finish_reason = _extract_finish_reason(response)
        usage_summary = _format_usage(response)
        if not finish_reason.endswith("STOP"):
            last_error = ValueError(f"Incomplete Gemini response: finish_reason={finish_reason}")
            last_raw_text = getattr(response, "text", None) or ""
            log(f"  {log_label} attempt {attempt + 1} incomplete ({finish_reason}){usage_summary}")
            continue

        last_raw_text = response.text or ""
        try:
            parsed = parse_and_validate_translations(last_raw_text, batch_originals)
            if usage_summary:
                log(f"  {log_label} done{usage_summary}")
            return parsed
        except (json.JSONDecodeError, ValueError) as error:
            last_error = error
            log(f"  {log_label} attempt {attempt + 1} validation failed: {error}{usage_summary}")

    raise ValueError(f"Failed after {args.repair_retries + 1} attempt(s): {last_error}")


def normalize_locale_filters(raw_locales: list[str] | None, available: set[str]) -> set[str]:
    if not raw_locales:
        return set(available) - {SOURCE_NAME}
    selected: set[str] = set()
    for token in raw_locales:
        for item in token.split(","):
            name = item.strip()
            if not name:
                continue
            if name in available:
                selected.add(name)
            elif name.lower() == "en":
                selected.add(ENGLISH_NAME)
            else:
                candidate = f"Strings.{name}.resx"
                matches = [loc for loc in available if loc.lower() == candidate.lower()]
                if not matches:
                    raise ValueError(f"Unknown locale filter {name!r}; expected one of {sorted(available)}")
                selected.update(matches)
    selected.discard(SOURCE_NAME)
    return selected


def should_retranslate(key: str, args: argparse.Namespace) -> bool:
    if args.retranslate_all:
        return True
    if key in args.retranslate_keys_set:
        return True
    return any(key.startswith(prefix) for prefix in args.retranslate_prefix)


def _dir_key(directory: Path) -> str:
    resolved = directory.resolve()
    try:
        return resolved.relative_to(ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def _display_path(path: Path) -> str:
    resolved = path.resolve()
    try:
        return resolved.relative_to(ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def collect_project_states(directories: list[Path]) -> tuple[dict[str, ET.Element], dict[str, dict[str, str]]]:
    sources_xml: dict[str, ET.Element] = {}
    sources_values: dict[str, dict[str, str]] = {}
    for directory in directories:
        rel_dir = _dir_key(directory)
        source_path = directory / SOURCE_NAME
        source_root = read_resx(source_path)
        sources_xml[rel_dir] = source_root
        sources_values[rel_dir] = read_values(source_root, source_path)
    return sources_xml, sources_values


def collect_locale_state(
    directories: list[Path],
    sources_values: dict[str, dict[str, str]],
    filename: str,
    args: argparse.Namespace,
) -> tuple[dict[str, dict[str, str]], dict[str, list[str]], dict[str, bool], dict[str, str]]:
    existing_by_dir: dict[str, dict[str, str]] = {}
    pending_by_dir: dict[str, list[str]] = {}
    exists_by_dir: dict[str, bool] = {}
    memory: dict[str, str] = {}

    for directory in directories:
        rel_dir = _dir_key(directory)
        path = directory / filename
        exists = path.is_file()
        exists_by_dir[rel_dir] = exists
        existing = read_values(read_resx(path), path) if exists else {}
        existing_by_dir[rel_dir] = existing

        pending: list[str] = []
        for key, original in sources_values[rel_dir].items():
            if not original or key.startswith(COPY_PREFIXES):
                continue
            current = existing.get(key)
            if current and not should_retranslate(key, args):
                memory[key] = current
            else:
                pending.append(key)
        pending_by_dir[rel_dir] = pending

    return existing_by_dir, pending_by_dir, exists_by_dir, memory


def sync_locale(
    filename: str,
    directories: list[Path],
    sources_xml: dict[str, ET.Element],
    sources_values: dict[str, dict[str, str]],
    english_by_dir: dict[str, dict[str, str]] | None,
    glossary: dict,
    system_instruction: str,
    shared_corpus_text: str,
    client,
    args: argparse.Namespace,
    cached_content_name: str | None = None,
) -> None:
    existing_by_dir, pending_by_dir, exists_by_dir, memory = collect_locale_state(
        directories, sources_values, filename, args
    )
    sample_dir = next((d for d in directories if (d / filename).is_file()), directories[0])
    language = language_name(sample_dir, filename)

    for directory in directories:
        rel_dir = _dir_key(directory)
        originals = sources_values[rel_dir]
        existing = existing_by_dir[rel_dir]
        pending = pending_by_dir[rel_dir]
        values: dict[str, str] = {}

        for key, original in originals.items():
            if not original or key.startswith(COPY_PREFIXES):
                values[key] = existing.get(key) or original
            elif key not in pending:
                values[key] = existing[key]

        path = directory / filename
        display_path = _display_path(path)
        if not pending:
            if exists_by_dir[rel_dir] and list(existing.items()) == [
                (key, values[key]) for key in originals
            ]:
                continue
            if args.dry_run:
                log(f"[dry-run] {display_path}: sync key order/metadata (0 translations)")
                continue
            write_resx(path, sources_xml[rel_dir], {key: values[key] for key in originals}, language)
            log(f"Updated {display_path} (key order/copy sync)")
            continue

        batches_list = semantic_batches(pending, args.batch_size)
        if args.dry_run:
            log(
                f"[dry-run] {display_path} ({language}): "
                f"{len(pending)} key(s) in {len(batches_list)} batch(es)"
            )
            continue

        for index, keys in enumerate(batches_list, 1):
            batch_items: list[dict[str, str]] = []
            for key in keys:
                item: dict[str, str] = {"key": key, "zh-hans": originals[key]}
                if english_by_dir is not None and key in english_by_dir.get(rel_dir, {}):
                    item["en"] = english_by_dir[rel_dir][key]
                if existing.get(key):
                    item["previous"] = existing[key]
                batch_items.append(item)

            label = f"{display_path} [{index}/{len(batches_list)}]"
            log(f"Translating {label} ({len(keys)} keys)...")
            translated = translate_batch(
                client=client,
                args=args,
                system_instruction=system_instruction,
                shared_corpus_text=shared_corpus_text,
                filename=filename,
                language=language,
                glossary=glossary,
                memory=memory,
                batch_items=batch_items,
                cached_content_name=cached_content_name,
                log_label=label,
            )
            values.update(translated)
            memory.update(translated)

        write_resx(path, sources_xml[rel_dir], {key: values[key] for key in originals}, language)
        log(f"Updated {display_path}")


def load_english_by_dir(directories: list[Path]) -> dict[str, dict[str, str]]:
    result: dict[str, dict[str, str]] = {}
    for directory in directories:
        rel_dir = _dir_key(directory)
        en_path = directory / ENGLISH_NAME
        result[rel_dir] = read_values(read_resx(en_path), en_path) if en_path.is_file() else {}
    return result


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Synchronize RESX translations using Gemini.")
    parser.add_argument(
        "--api-key",
        default=os.environ.get("GEMINI_API_KEY") or os.environ.get("GOOGLE_API_KEY"),
        help="Gemini API key (defaults to GEMINI_API_KEY or GOOGLE_API_KEY).",
    )
    parser.add_argument(
        "--base-url",
        default=os.environ.get("GEMINI_BASE_URL") or None,
        help="Optional custom Gemini API base URL (defaults to GEMINI_BASE_URL).",
    )
    parser.add_argument(
        "--model-id",
        default=os.environ.get("MODEL_ID") or DEFAULT_MODEL_ID,
        help=f"Gemini model ID (default: {DEFAULT_MODEL_ID}).",
    )
    parser.add_argument(
        "--thinking-level",
        choices=THINKING_LEVELS,
        default=os.environ.get("THINKING_LEVEL") or DEFAULT_THINKING_LEVEL,
        help=f"Gemini thinking level (default: {DEFAULT_THINKING_LEVEL}).",
    )
    parser.add_argument(
        "--max-output-tokens",
        type=int,
        default=32768,
        help="Combined thinking + output token cap per request.",
    )
    parser.add_argument(
        "--batch-size",
        type=int,
        default=150,
        help="Target maximum keys per semantic batch.",
    )
    parser.add_argument(
        "--concurrency",
        type=int,
        default=4,
        help="Max concurrent target locales during phase 2.",
    )
    parser.add_argument(
        "--max-retries",
        type=int,
        default=3,
        help="HTTP transport retries for transient Gemini API failures.",
    )
    parser.add_argument(
        "--repair-retries",
        type=int,
        default=2,
        help="Validation self-repair retries when model output fails checks.",
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=180,
        help="Request timeout in seconds.",
    )
    parser.add_argument("--i18n-path", type=Path, action="append", help="Sync only this directory; repeatable.")
    parser.add_argument(
        "--locale",
        action="append",
        help="Target locale(s) to sync (e.g. en, zh-hant, Strings.ja.resx); repeatable or comma-separated.",
    )
    parser.add_argument(
        "--retranslate-keys",
        action="append",
        default=[],
        help="Exact key(s) to retranslate even if already present; repeatable or comma-separated.",
    )
    parser.add_argument(
        "--retranslate-prefix",
        action="append",
        default=[],
        help="Key prefix(es) to retranslate; repeatable or comma-separated.",
    )
    parser.add_argument(
        "--retranslate-all",
        action="store_true",
        help="Retranslate all non-copied keys in the selected locales/directories.",
    )
    parser.add_argument(
        "--use-explicit-cache",
        action="store_true",
        help="Create an explicit Gemini Context Cache for the shared corpus during phase 2.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Print pending translation plan without calling the Gemini API.",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.batch_size < 1:
        parser.error("--batch-size must be positive")
    if args.concurrency < 1:
        parser.error("--concurrency must be positive")
    if args.max_output_tokens < 1024:
        parser.error("--max-output-tokens must be at least 1024")
    if not args.dry_run and not args.api_key:
        parser.error("Provide --api-key or set GEMINI_API_KEY / GOOGLE_API_KEY (or use --dry-run).")

    args.retranslate_keys_set = {
        item.strip()
        for token in args.retranslate_keys
        for item in token.split(",")
        if item.strip()
    }
    args.retranslate_prefix = [
        item.strip()
        for token in args.retranslate_prefix
        for item in token.split(",")
        if item.strip()
    ]

    try:
        all_locales = expected_locales()
        directories = args.i18n_path or project_directories()
        for directory in directories:
            all_locales |= locale_files(directory)
        target_locales = normalize_locale_filters(args.locale, all_locales)

        glossary = load_glossary()
        system_instruction = build_system_instruction(glossary)
        sources_xml, sources_values = collect_project_states(directories)

        client = None if args.dry_run else build_client(args.api_key, args.base_url, args.timeout, args.max_retries)
        try:
            # Phase 1: Always synchronize English first so other locales have up-to-date bilingual source context.
            if ENGLISH_NAME in target_locales:
                phase1_corpus = build_shared_corpus_text(sources_values, None)
                sync_locale(
                    filename=ENGLISH_NAME,
                    directories=directories,
                    sources_xml=sources_xml,
                    sources_values=sources_values,
                    english_by_dir=None,
                    glossary=glossary,
                    system_instruction=system_instruction,
                    shared_corpus_text=phase1_corpus,
                    client=client,
                    args=args,
                )

            other_locales = sorted(target_locales - {ENGLISH_NAME})
            if other_locales:
                english_by_dir = load_english_by_dir(directories)
                phase2_corpus = build_shared_corpus_text(sources_values, english_by_dir)
                explicit_cache_name: str | None = None

                if client is not None and args.use_explicit_cache:
                    from google.genai import types

                    cache = client.caches.create(
                        model=args.model_id,
                        config=types.CreateCachedContentConfig(
                            system_instruction=system_instruction,
                            contents=[
                                types.Content(
                                    role="user",
                                    parts=[types.Part.from_text(text=phase2_corpus)],
                                )
                            ],
                            ttl="1800s",
                        ),
                    )
                    explicit_cache_name = cache.name
                    log(f"Created explicit Gemini cache: {explicit_cache_name}")

                try:
                    if args.concurrency == 1 or len(other_locales) == 1 or args.dry_run:
                        for filename in other_locales:
                            sync_locale(
                                filename=filename,
                                directories=directories,
                                sources_xml=sources_xml,
                                sources_values=sources_values,
                                english_by_dir=english_by_dir,
                                glossary=glossary,
                                system_instruction=system_instruction,
                                shared_corpus_text=phase2_corpus,
                                client=client,
                                args=args,
                                cached_content_name=explicit_cache_name,
                            )
                    else:
                        with ThreadPoolExecutor(max_workers=min(args.concurrency, len(other_locales))) as executor:
                            futures = {
                                executor.submit(
                                    sync_locale,
                                    filename,
                                    directories,
                                    sources_xml,
                                    sources_values,
                                    english_by_dir,
                                    glossary,
                                    system_instruction,
                                    phase2_corpus,
                                    client,
                                    args,
                                    explicit_cache_name,
                                ): filename
                                for filename in other_locales
                            }
                            for future in as_completed(futures):
                                filename = futures[future]
                                try:
                                    future.result()
                                except Exception as error:
                                    raise ValueError(f"{filename}: {error}") from error
                finally:
                    if client is not None and explicit_cache_name:
                        try:
                            client.caches.delete(name=explicit_cache_name)
                        except Exception:
                            pass
        finally:
            if client is not None and hasattr(client, "close"):
                client.close()
    except Exception as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
