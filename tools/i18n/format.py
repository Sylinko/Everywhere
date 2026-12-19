import argparse
from dataclasses import dataclass
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from xml.sax.saxutils import escape

from catalog import ROOT, SOURCE_NAME, project_directories


DATA_BLOCK_RE = re.compile(r"(?m)^([ \t]*)<data\b[^>]*>.*?</data>", re.DOTALL)
COMMENT_RE = re.compile(r"<!--\s*.*?\s*-->")


@dataclass(frozen=True)
class ResxStructure:
    has_bom: bool
    eol: str
    indent: str
    value_indent: str
    preamble: str
    trailer: str
    existing_values: dict[str, str]
    raw_blocks: dict[str, str]


def _parse_resx_structure(path: Path) -> ResxStructure:
    raw = path.read_bytes()
    has_bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw.decode("utf-8-sig" if has_bom else "utf-8")
    eol = "\r\n" if "\r\n" in text else "\n"

    try:
        root = ET.fromstring(text)
    except ET.ParseError as error:
        raise ValueError(f"{path}: {error}") from error
    if root.tag != "root":
        raise ValueError(f"{path}: expected a RESX <root> element")

    xml_entries = root.findall("data")
    matches = list(DATA_BLOCK_RE.finditer(text))
    if len(matches) != len(xml_entries):
        raise ValueError(
            f"{path}: regex matched {len(matches)} <data> block(s) but XML parsed {len(xml_entries)}"
        )

    existing_values: dict[str, str] = {}
    raw_blocks: dict[str, str] = {}
    for match in matches:
        block = match.group(0)
        try:
            elem = ET.fromstring(block)
        except ET.ParseError as error:
            raise ValueError(f"{path}: {error}") from error
        key = elem.get("name")
        value_node = elem.find("value")
        if not key or value_node is None or key in existing_values:
            raise ValueError(f"{path}: missing name/value or duplicate RESX key {key!r}")
        existing_values[key] = value_node.text or ""
        raw_blocks[key] = block

    if matches:
        indent = matches[0].group(1)
        val_match = re.search(r"(?m)^([ \t]*)<value\b", matches[0].group(0))
        value_indent = val_match.group(1) if val_match else indent * 2
        preamble = text[:matches[0].start()]
        trailer = text[matches[-1].end():]
    else:
        indent = "    "
        value_indent = "        "
        closing_index = text.rfind("</root>")
        if closing_index == -1:
            raise ValueError(f"{path}: missing </root> closing tag")
        preamble = text[:closing_index]
        if preamble and not preamble.endswith(("\n", "\r")):
            preamble += eol
        trailer = text[closing_index:]

    return ResxStructure(
        has_bom=has_bom,
        eol=eol,
        indent=indent,
        value_indent=value_indent,
        preamble=preamble,
        trailer=trailer,
        existing_values=existing_values,
        raw_blocks=raw_blocks,
    )


def _render_data_block(key: str, value: str, indent: str, value_indent: str, eol: str) -> str:
    escaped_key = escape(key, {'"': "&quot;"})
    normalized_value = value.replace("\r\n", "\n").replace("\n", eol)
    escaped_value = escape(normalized_value)
    return (
        f'{indent}<data name="{escaped_key}" xml:space="preserve">{eol}'
        f"{value_indent}<value>{escaped_value}</value>{eol}"
        f"{indent}</data>"
    )


def write_resx_preserving_style(
    path: Path,
    values: dict[str, str],
    template_path: Path | None = None,
    language: str | None = None,
) -> bool:
    """Write RESX keys in strict ASCII order while preserving existing file style."""
    ordered_keys = sorted(values)

    if path.is_file():
        struct = _parse_resx_structure(path)
        if (
            list(struct.existing_values.keys()) == ordered_keys
            and all(struct.existing_values[key] == values[key] for key in ordered_keys)
        ):
            return False

        blocks = [
            struct.raw_blocks[key]
            if key in struct.raw_blocks and struct.existing_values[key] == values[key]
            else _render_data_block(key, values[key], struct.indent, struct.value_indent, struct.eol)
            for key in ordered_keys
        ]
        preamble = struct.preamble
        trailer = struct.trailer
        eol = struct.eol
        has_bom = struct.has_bom
    else:
        resolved_template = template_path or (path.parent / SOURCE_NAME)
        struct = _parse_resx_structure(resolved_template)
        preamble = struct.preamble
        if language and COMMENT_RE.search(preamble):
            preamble = COMMENT_RE.sub(f"<!-- {language} -->", preamble, count=1)

        blocks = [
            _render_data_block(key, values[key], struct.indent, struct.value_indent, struct.eol)
            for key in ordered_keys
        ]
        trailer = struct.trailer
        eol = struct.eol
        has_bom = struct.has_bom

    if blocks:
        output = preamble + eol.join(blocks) + trailer
    else:
        output = preamble + trailer

    encoded = (("\ufeff" + output) if has_bom else output).encode("utf-8")
    path.write_bytes(encoded)
    return True


def format_resx_file(path: Path, check_only: bool = False) -> bool:
    """Sort RESX <data> entries by ASCII key order. Returns True if unsorted or modified."""
    struct = _parse_resx_structure(path)
    ordered_keys = sorted(struct.existing_values)
    if list(struct.existing_values.keys()) == ordered_keys:
        return False
    if check_only:
        return True
    return write_resx_preserving_style(path, struct.existing_values)


def _display_path(path: Path) -> str:
    resolved = path.resolve()
    try:
        return resolved.relative_to(ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Sort RESX <data> entries in strict ASCII key order while preserving style."
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Check whether all RESX files are sorted without modifying any files.",
    )
    parser.add_argument(
        "--i18n-path",
        type=Path,
        action="append",
        help="Format or check only this I18N directory; repeatable.",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    directories = args.i18n_path or project_directories()

    total_files = 0
    changed_files: list[str] = []

    for directory in directories:
        for resx in sorted(directory.glob("Strings*.resx")):
            total_files += 1
            if format_resx_file(resx, check_only=args.check):
                changed_files.append(_display_path(resx))

    if args.check:
        if changed_files:
            print(f"Found {len(changed_files)} unsorted i18n file(s):")
            for rel in changed_files:
                print(f"  - {rel}")
            return 1
        print(f"All {total_files} i18n file(s) are properly sorted.")
        return 0

    if changed_files:
        print(f"Formatted {len(changed_files)} of {total_files} i18n file(s):")
        for rel in changed_files:
            print(f"  - {rel}")
    else:
        print(f"All {total_files} i18n file(s) are already sorted.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
