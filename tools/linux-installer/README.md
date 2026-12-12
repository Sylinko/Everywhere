# Everywhere Linux installer

This directory contains the independently versioned installer source for review. Installer updates are distributed directly from this directory on the official main branch. `installer.py` requires Python 3.9+ and uses only its standard library. This replaces the former `everywhere-linux-updater` experiment; that directory is retired.

The application package includes a generated snapshot of this installer. `ew update` starts it before desktop initialization, passes the saved channel and delegates HTTPS to the existing application proxy transport. The installer checks its own release manifest first, verifies newer code, caches it in a private per-user directory, and runs it with the same arguments. Package-owned files are never rewritten by self-update. Network failure uses the bundled version with a visible message; invalid metadata or a checksum failure stops execution.

## Download sources

The application source is the official **Sylinko/Everywhere** repository. The DEB, RPM and Arch backends select Stable and Canary from that repository's published GitHub Releases, including pagination. Drafts, inconsistent channels and installer-only tags are ignored. The newest release must have the required asset; older releases are not silently substituted. Downloads validate HTTPS, size, SHA256 and native package metadata. On NixOS the selected flake supplies the package and its fixed-output hash.

The installer checks the manifest hosted by the official download center:

```
https://download.sylinko.com/everywhere/linux/installer.json
```

The manifest points to `installer.py` hosted alongside it (and maintained in this directory). To distribute an update, increment `INSTALLER_VERSION`, run `python3 build-manifest.py`, and commit the script and manifest together to main; `download-center` proxies directly from `main`. The bootstrap is `install.sh` in this directory.

An unavailable manifest falls back to the bundled engine for `ew update`; the bootstrap requires a valid manifest.

The installer consumes the schema-1 website catalog at `https://download.sylinko.com/everywhere/linux/releases.json` by default. Use `--catalog github:Sylinko/Everywhere` or `--catalog https://HOST/releases.json` to select another source. There is no HTML scraping. Explicit absolute manifest files are also supported for staging; they are trust inputs, not verification bypasses. `EVERYWHERE_INSTALLER_MANIFEST` configures the shell bootstrap's HTTPS manifest location.

## Usage

```sh
python3 installer.py install
python3 installer.py update --channel canary
python3 installer.py update --dry-run --channel canary
python3 installer.py install --mirror github
python3 installer.py install --mirror https://mirror.example.test/
python3 installer.py --no-installer-update --channel stable
```

A clean installation without an explicit channel opens an English Up/Down menu. Enter selects; Esc/Ctrl+C cancels. It reads `/dev/tty`, including through `curl | sh`. Package-manager confirmation also reads the controlling terminal when the original stdin is a pipe. Without a terminal, supply `--channel`; package confirmations are not automatically accepted.

Existing updates use the application's saved channel, or infer the installed build's channel when run standalone. No silent downgrade or same-version reinstall is performed. Disabling the app's automatic checks does not disable an explicit terminal update. An application restart is required to run newly installed code; the installer does not terminate the application.

## Initial backend scope

- Ubuntu 24.04+ (and Ubuntu/Debian-based derivatives such as Linux Mint 22+, Pop!_OS 24+) and Debian 13+: local DEB installed with apt, including dependency resolution.
- Fedora 40+ (and Fedora-based derivatives): local RPM installed with dnf. Published official releases must actually contain an RPM asset; older tags may not.
- Arch, EndeavourOS, Manjaro, CachyOS, Garuda and Arch-based derivatives: the verified official tar.zst is repackaged with makepkg and installed with `pacman -U`. No AUR helper, repository-target lookup or full system upgrade. Artwork/license come from release assets, the official tar.zst payload or the same official tag's source files. Only regular files/directories are accepted in the application archive; traversal, symlinks and oversized expansion are rejected.
- NixOS on x86_64 supports a user profile, NixOS configuration or Home Manager. See below.
- Other releases, architectures without artifacts and OSTree systems fail explicitly. Ubuntu/Debian/Fedora require separate native transaction acceptance for this installer revision.

On NixOS the bootstrap can run Python in a temporary `nix shell`. On other systems it reports a missing interpreter. Arch packaging requires makepkg, fakeroot and zstd. makepkg resolves missing application dependencies through its normal --syncdeps transaction. Native package managers retain dependency/signature checks and their ordinary confirmation prompts. Installing through this tool can subsequently be superseded by an explicit package-source operation; this tool does not pin system packages or rewrite repository configuration.

## NixOS

On a clean machine, choose a user profile or request instructions for a declarative
configuration. All menus use ↑/↓ to navigate, Enter to select and Esc to cancel.
Rollback and cleanup confirmations start on Cancel. The channel picker offers Stable and Canary. A profile
installation uses `github:pasical/Everywhere-mirror#everywhere-bin` or
`#everywhere-canary`. Nix handles flake resolution and downloads with its own network
settings. Profile upgrades follow the original entry and channel in the manifest.

```sh
python3 installer.py install --nix-mode profile --channel stable
python3 installer.py install --nix-mode nixos --channel stable
python3 installer.py install --nix-mode home-manager --channel canary
ew update --nix-action list
ew update --nix-action upgrade --nix-profile ~/.nix-profile
ew update --nix-action rollback --nix-generation 12 --dry-run
ew update --nix-action prune --dry-run
```

`ew update` shows the current user's default and named profiles, Home Manager and
NixOS generations containing Everywhere. Supply `--nix-profile PATH` to select an
existing user profile outside the standard directories. Only generations with a
matching package or executable link count. An arbitrary cached Nix store output
does not establish an installation. Use `--nix-mode` to select one installation
method when several are present. If several user profiles match, specify the
profile path with `--nix-profile PATH`.

If you removed Everywhere and an earlier generation still contains it, you can
restore that generation. When `ew` is no longer on PATH, run the standalone
installer from this directory. Omit `--dry-run` to review and confirm the change.

```sh
python3 installer.py update --nix-action rollback --nix-profile ~/.nix-profile --dry-run
```

Rollback restores **the entire selected user profile**. A generation marked
**Same version** can change other packages while keeping the current Everywhere
version. Cleanup applies to earlier generations containing Everywhere. Choose
**Remove all**, **Keep latest** to retain the newest of those generations, or
**Cancel** (the default). Nix assigns generation numbers independently of
Everywhere versions. Both actions require confirmation on the
controlling terminal. Listing, rollback and cleanup skip installer self-update.
NixOS and Home Manager users receive instructions for their own configuration.
The updater leaves system rebuilds, configuration edits and garbage collection
to the user.

## Repository manifest protocol

Installer manifest, schema/protocol 1:

```json
{
  "schema": 1,
  "protocol": 1,
  "version": "0.1.0",
  "asset": {
    "url": "https://HOST/install/v0.1.0/installer.py",
    "size": 12345,
    "sha256": "64 lowercase hexadecimal characters"
  }
}
```

The installer version is independent of the application channel. HTTPS publication is the trust root; checksums from that publisher detect inconsistent/corrupted bytes and do not constitute an independent signature.

Website catalog, schema 1:

```json
{
  "schema": 1,
  "channels": {
    "canary": {
      "version": "0.9.0-canary.20261029.30",
      "assets": {
        "x64": {
          "deb": {"url": "https://HOST/application.deb", "size": 12345, "sha256": "..."},
          "rpm": {"url": "https://HOST/application.rpm", "size": 12345, "sha256": "..."},
          "tar.zst": {
            "url": "https://HOST/application.tar.zst", "size": 12345, "sha256": "...",
            "resources": {
              "icon": {"url": "https://HOST/icon.png", "size": 12345, "sha256": "..."},
              "license": {"url": "https://HOST/LICENSE", "size": 12345, "sha256": "..."}
            }
          }
        }
      }
    }
  }
}
```

Stable uses a separate `stable` entry with a stable version. arm64 uses an `arm64` architecture entry. Sizes and hashes above are illustrative; `build-manifest.py` generates real installer values. The two Arch resources are required for website catalogs. Future backend work belongs here, not in the application launcher.

## Export and verification

```sh
python3 tools/linux-installer/sync-bundle.py .
python3 tools/linux-installer/sync-bundle.py . --check
cd tools/linux-installer
python3 -m unittest discover -s tests -v
sh -n install.sh
python3 build-manifest.py
python3 build-manifest.py --check
```

The exporter touches only the named checkout's bundled Python file and generated installer tests. Run the exporter from the repository root after changing the installer source. The existing Linux proxy-transport tests stay in the application repository.

## Terminal presentation

The compact channel card uses the terminal's cyan/blue palette, rounded borders,
a highlighted selection and arrow-key navigation. Its visual reference is the
[Dank/Dux TUI styling](https://github.com/duxlabs-dev/dux-shell/blob/master/core/internal/tui/styles.go)
and [choice views](https://github.com/duxlabs-dev/dux-shell/blob/master/core/internal/tui/views_selection.go).
No new runtime package is required.

Downloads show actual received bytes, percentage, average transfer rate and ETA.
Standalone HTTPS reports chunks as they arrive. When running through ew update,
the UI observes the file written by the existing .NET download helper; the helper
protocol and application proxy behavior do not change. Canceling reaps the helper.
The bar adapts to narrow terminals. Redirected output has one completion line per
download; TERM=dumb disables cursor animation and NO_COLOR disables colors.
Native package-manager confirmations remain interactive.

`COPY-REVIEW.md` lists all installer-owned interface/error/bootstrap/help text.
Regenerate it with `python3 review-copy.py` after changing copy. Package-manager
output and OS-generated diagnostic details are owned by those components.

The first pushed application tag v0.9.0-canary.20261110.31 bundles installer 0.1.0.
Installer revisions are maintained in this directory independently of application
tags. Refresh an app snapshot explicitly with sync-bundle.py.
