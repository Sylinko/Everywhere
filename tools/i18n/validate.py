import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from pathlib import Path

from catalog import PLACEHOLDER, ROOT, SOURCE_NAME, expected_locales, locale_files, project_directories


def read_entries(path: Path) -> dict[str, str]:
    tree = ET.parse(path)
    entries: dict[str, str] = {}
    for node in tree.getroot().findall("./data"):
        key = node.attrib.get("name")
        value = node.find("value")
        if not key or value is None:
            raise ValueError(f"{path.relative_to(ROOT)} has a <data> entry missing name or <value>")
        if key in entries:
            raise ValueError(f"{path.relative_to(ROOT)} has duplicate key: {key}")
        entries[key] = value.text or ""
    return entries


def main() -> int:
    errors: list[str] = []
    owners: dict[str, Path] = {}
    duplicates: dict[str, list[Path]] = defaultdict(list)

    i18n_dirs = project_directories()
    locales = expected_locales()

    for i18n_dir in i18n_dirs:
        for name in sorted(locales - locale_files(i18n_dir)):
            errors.append(f"Missing locale file: {(i18n_dir / name).relative_to(ROOT)}")
        source = i18n_dir / SOURCE_NAME
        if not source.is_file():
            continue
        try:
            source_entries = read_entries(source)
        except (ET.ParseError, ValueError) as error:
            errors.append(str(error))
            continue

        source_key_set = set(source_entries)

        for key in source_entries:
            if key in owners:
                duplicates[key].extend([owners[key], source])
            else:
                owners[key] = source

        for resx in sorted(i18n_dir.glob("Strings*.resx")):
            rel = resx.relative_to(ROOT)
            try:
                entries = read_entries(resx)
            except (ET.ParseError, ValueError) as error:
                errors.append(str(error))
                continue

            keys = set(entries)
            missing = source_key_set - keys
            extra = keys - source_key_set
            if missing:
                errors.append(f"{rel} is missing {len(missing)} key(s): {', '.join(sorted(missing)[:5])}")
            if extra:
                errors.append(f"{rel} has {len(extra)} extra key(s): {', '.join(sorted(extra)[:5])}")

            if resx.name == SOURCE_NAME:
                continue

            empty_keys = [
                key for key in source_entries
                if key in entries and source_entries[key].strip() and not entries[key].strip()
            ]
            if empty_keys:
                errors.append(f"{rel} has {len(empty_keys)} empty translation(s): {', '.join(empty_keys[:5])}")

            placeholder_mismatches = [
                key for key in source_entries
                if key in entries and Counter(PLACEHOLDER.findall(source_entries[key])) != Counter(PLACEHOLDER.findall(entries[key]))
            ]
            if placeholder_mismatches:
                errors.append(
                    f"{rel} has {len(placeholder_mismatches)} placeholder mismatch(es): "
                    f"{', '.join(placeholder_mismatches[:5])}"
                )

    for key, paths in sorted(duplicates.items()):
        locations = ", ".join(sorted({str(path.relative_to(ROOT)) for path in paths}))
        errors.append(f"Duplicate key {key}: {locations}")

    if errors:
        print("I18N validation failed:")
        for error in errors:
            print(f"  - {error}")
        return 1

    print(f"I18N validation passed for {len(i18n_dirs)} project(s), {len(owners)} key(s).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
