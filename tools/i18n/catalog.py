import re
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SRC = ROOT / "src"
MODS = ROOT / "mods"
CORE_I18N = SRC / "Everywhere.Core" / "I18N"
SOURCE_NAME = "Strings.zh-hans.resx"
ENGLISH_NAME = "Strings.resx"
# .NET format items, escaped braces, and the named tokens shown in prompt-related UI.
PLACEHOLDER = re.compile(r"\{\{|\}\}|\{(?:[0-9]+(?:,\s*-?[0-9]+)?(?::[^{}]+)?|[A-Za-z_][A-Za-z_0-9]*)\}")


def project_directories() -> list[Path]:
    candidates = [
        path
        for root in (SRC, MODS)
        if root.is_dir()
        for path in root.glob("*/I18N")
        if any(path.glob("Strings*.resx"))
    ]
    return sorted(candidates, key=lambda path: path.relative_to(ROOT).as_posix())


def locale_files(directory: Path) -> set[str]:
    return {path.name for path in directory.glob("Strings*.resx")}


def expected_locales() -> set[str]:
    """Core ships every supported locale. The neutral resource is English."""
    names = locale_files(CORE_I18N)
    if not {ENGLISH_NAME, SOURCE_NAME} <= names:
        raise ValueError(f"Missing English or Simplified Chinese resources in {CORE_I18N}")
    return names
