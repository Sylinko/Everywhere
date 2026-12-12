# Installer copy review — 0.4.0

English text is listed exactly as owned by the installer. Braces mark runtime values.
Native package-manager messages, operating-system exception details and argparse-generated
usage/invalid-argument syntax are supplied by those components, not fixed installer copy.

## Normal interface

| ID | Key | English |
| --- | --- | --- |
| U01 | title | Everywhere |
| U02 | tagline | Context-aware Desktop AI Assistant |
| U03 | channel | Release channel |
| U04 | channel_compact | Channel |
| U05 | stable | Stable |
| U06 | stable_desc | Recommended release |
| U07 | canary | Canary |
| U08 | canary_desc | Preview of upcoming changes |
| U09 | keys | ↑/↓ Navigate    Enter Select    Esc Cancel |
| U10 | keys_compact | ↑↓  Enter  Esc |
| U11 | system_label | System |
| U12 | desktop_label | Desktop |
| U13 | checking_installer | Checking installer |
| U14 | bundled_installer | Using bundled installer (check unavailable). |
| U15 | using_installer | Installer {version} |
| U16 | checking_release | Checking releases |
| U17 | target | {version} ({channel}) |
| U18 | download | Download |
| U19 | retry | Retrying download ({attempt}/3) |
| U20 | verify | Verifying |
| U21 | prepare | Preparing package |
| U22 | install | Installing |
| U23 | installed | Installed {version} |
| U24 | updated | Updated to {version} |
| U25 | open | Open Everywhere from your app menu, or run: Everywhere |
| U26 | launch_update | Run anytime in terminal: ew update |
| U27 | hyprland_tip | Tip: Install grim and wl-clipboard for screenshot & selection support. |
| U28 | restart | Restart Everywhere. |
| U29 | current | Already up to date. |
| U30 | older | No newer version in this channel. |
| U31 | preview | Preview complete. |
| U32 | failed | Installation failed: {error} |
| U33 | canceled | Canceled. |
| U34 | nix_install | Installation method |
| U35 | nix_profile | Nix profile |
| U36 | nix_system | NixOS |
| U37 | nix_home | Home Manager |
| U38 | nix_install_now | Install now |
| U39 | nix_system_steps | Show system configuration steps |
| U40 | nix_home_steps | Show user configuration steps |
| U41 | nix_versions | Everywhere versions |
| U42 | nix_empty | No Everywhere versions found in your profiles or NixOS generations. |
| U43 | nix_select | Select installation |
| U44 | nix_manage | Manage Everywhere |
| U45 | nix_upgrade | Update |
| U46 | nix_upgrade_desc | Upgrade Everywhere in this profile |
| U47 | nix_rollback | Roll back |
| U48 | nix_rollback_desc | Restore a profile generation |
| U49 | nix_prune | Clean up |
| U50 | nix_prune_desc | Remove older profile generations |
| U51 | nix_pick_generation | Restore profile generation |
| U52 | nix_confirm_rollback | Roll back all packages in this profile to generation {number} (Everywhere {versions})? |
| U53 | nix_cleanup | Clean up older generations |
| U54 | nix_cleanup_scope | Cleanup removes rollback history for all packages in these generations. |
| U55 | nix_cleanup_candidates | Older generations  {numbers} |
| U56 | nix_remove_all | Remove all |
| U57 | nix_remove_all_desc | Delete all older generations |
| U58 | nix_keep_latest | Keep latest |
| U59 | nix_keep_latest_desc | Keep generation {number} for rollback |
| U60 | nix_confirm | Confirm profile change |
| U61 | nix_cancel | Cancel |
| U62 | nix_managed | Everywhere is managed by {manager}. Check {setting} (usually in {path}). |
| U63 | nix_config | Add Everywhere to {setting} (usually in {path}). |
| U64 | nix_input | In flake.nix, add this input and pass inputs to the module. |
| U65 | nix_package | Add this package to {setting}. |
| U66 | nix_update_input | If your input is named everywhere, run this in the directory containing flake.nix. |
| U67 | nix_rebuild | Apply with your usual configuration arguments. |
| U68 | nix_module | For Home Manager as a NixOS module, use sudo nixos-rebuild switch. |
| U69 | nix_external | Automatic updates require one Everywhere flake entry. Update this package through its original source. |
| U70 | nix_nothing_to_prune | No older generations to remove. |
| U71 | nix_changed | Active Everywhere version in this profile: {versions} |
| U72 | nix_pruned | Removed the selected generations. Nix garbage collection controls when storage is reclaimed. |
| U73 | nix_restore | Restore |
| U74 | nix_removed | Everywhere was removed from this profile. Rolling back restores all packages in the selected generation. |
| U75 | nix_same_version | Same version |
| U76 | nix_unchanged | This changes the profile, but keeps Everywhere at {versions}. |

Progress data: percentage; received/total bytes; average speed; estimated remaining time.
Units: `B`, `KiB`, `MiB`, `GiB`, `/s`. Unknown remaining time: `--:--`.
Native stages keep their normal interactive confirmations.

## Installer errors

| ID | English |
| --- | --- |
| E01 | Only Linux x86_64 and aarch64 assets are published. |
| E02 | Refusing a non-HTTPS redirect. |
| E03 | Download timed out. |
| E04 | Download exceeds its size limit. |
| E05 | Download failed using the application network settings. |
| E06 | Only HTTPS downloads are allowed. |
| E07 | Invalid application download transport. |
| E08 | Application transport returned an invalid response. |
| E09 | Response exceeds expected size limit. |
| E10 | GitHub API rate limit exceeded. Use the default catalog or set GITHUB_TOKEN. |
| E11 | Download HTTP {exc.code}: {url} |
| E12 | Download failed: {exc} |
| E13 | Expected a version string. |
| E14 | Unsupported version: {value} |
| E15 | Manifest must be an HTTPS URL or an explicit absolute file path. |
| E16 | Invalid download metadata. |
| E17 | Download size or SHA256 mismatch. |
| E18 | Unsupported installer protocol. |
| E19 | Installer is too large. |
| E20 | Installer cache must be private and owned by the current user. |
| E21 | Unsafe installer cache entry. |
| E22 | Choose --channel stable or --channel canary in a terminal. |
| E23 | Run this operation in a terminal to choose or confirm a Nix profile action. |
| E24 | This immutable system is not supported. |
| E25 | Unsupported system: {raw_distro} {raw_version}. |
| E26 | Required system tool is missing: {manager} |
| E27 | Unexpected installed package identity. |
| E28 | Multiple Everywhere packages are installed. |
| E29 | Invalid release repository. |
| E30 | Invalid release response. |
| E31 | Release history exceeds the complete scan limit. |
| E32 | Expected a release object. |
| E33 | Unsupported download catalog. |
| E34 | Expected release channels. |
| E35 | No Linux release is available for {channel}. |
| E36 | Expected a channel release object. |
| E37 | Release channel and version disagree. |
| E38 | Expected release assets by architecture. |
| E39 | No supported Linux download is available for this system. |
| E40 | Mirror must be official, github, or an HTTPS URL. |
| E41 | Run the installer as a normal user, without sudo. |
| E42 | Arch packaging requires makepkg and zstd. |
| E43 | Unsafe archive path. |
| E44 | Unsupported archive entry; only regular files and directories are allowed. |
| E45 | Expanded archive is too large. |
| E46 | Archive decompression failed. |
| E47 | The download is not an Everywhere application archive. |
| E48 | Arch packaging did not produce exactly one package. |
| E49 | Package identity/version/architecture differs from download metadata. |
| E50 | sudo is required for the package transaction. |
| E51 | Updater cache directory has unsafe ownership or permissions. |
| E52 | Another updater is already running. |
| E53 | No matching earlier generation contains Everywhere. |
| E54 | The selected profile changed. Check its generations and try again. |
| E55 | Could not verify profile cleanup. |
| E56 | Required system tool is missing: nix-env |
| E57 | Could not verify the active Everywhere generation. |
| E58 | The Everywhere binary flake currently publishes x86_64-linux only. |
| E59 | Multiple Nix profiles found. Select one with --nix-profile PATH. |
| E60 | Select an installation with --nix-mode or --nix-profile. |
| E61 | No active Everywhere installation found in the selected Nix profiles. |
| E62 | This installer supports Linux only. |
| E63 | Use HTTPS_PROXY for standalone installation; --proxy requires ew update. |
| E64 | Everywhere is not installed. Run the installer without update first. |
| E65 | Packaging resource is too large. |
| E66 | The release is missing required packaging resources. |
| E67 | Missing packaging resource: {label} |
| E68 | Installation changed while downloading; please retry. |
| E69 | Installation completed without the expected version. Check the package manager output. |

Every E message is displayed through `Installation failed: {error}`.

## Bootstrap

| ID | English |
| --- | --- |
| B01 | Unsupported system. This installer supports Linux only. |
| B02 | Python 3.9+ is required to run the Everywhere installer. |
| B03 | Install it first: sudo pacman -S --needed python |
| B04 | Install it first: sudo apt-get update && sudo apt-get install -y python3 |
| B05 | Install it first: sudo dnf install -y python3 |
| B06 | Install python3 (3.9+) using your system package manager, then run this command again. |
| B07 | HTTPS is required. |
| B08 | Download exceeds its size limit. |
| B09 | Unsupported installer protocol. |
| B10 | Invalid installer metadata. |
| B11 | Installer checksum mismatch. |
| B12 | Checking installer |
| B13 | Download |
| B14 | Verifying |
| B15 | Installation failed: {error} |
| B16 | Canceled. |

## CLI help

| ID | Option | English |
| --- | --- | --- |
| H01 | --no-installer-update | use the current verified installer |
| H02 | --mirror | select official, github, or an HTTPS GitHub mirror prefix |
| H03 | --proxy | override application proxy for this invocation |
| H04 | --nix-mode | choose the NixOS installation method or configuration |
| H05 | --nix-action | manage NixOS installations with ew update |
| H06 | --nix-profile | select an existing user Nix profile |
| H07 | --nix-generation | select a generation for Nix rollback |

Program: `Everywhere installer`. Actions: `install`, `update`.
Channel values: `stable`, `canary`, `auto`. The compatibility `--apply` flag is hidden.

## Interface sample

```text
  ╭─────────╮  █▀▀▀ █   █ █▀▀▀ █▀▀▄ █   █ █   █ █  █ █▀▀▀ █▀▀▄ █▀▀▀
  │  █   █  │  █▀▀  ▀▄ ▄▀ █▀▀  █▀▀▄  ▀█▀  █ █ █ █▀▀█ █▀▀  █▀▀▄ █▀▀ 
  │         │  ▀▀▀▀   ▀   ▀▀▀▀ ▀  ▀   ▀    ▀ ▀  ▀  ▀ ▀▀▀▀ ▀  ▀ ▀▀▀▀
  ╰─────────╯  Context-aware Desktop AI Assistant

  System    Arch Linux (x86_64)  [pacman]
  Desktop   Hyprland (Wayland)  [Full integration]

╭─ Release channel ────────────────────────────────╮
│ ❯ Stable   Recommended release                   │
│   Canary   Preview of upcoming changes           │
╰──────────────────────────────────────────────────╯
↑/↓ Navigate    Enter Select    Esc Cancel

Checking releases
◆ 0.9.0-canary.20261110.31 (Canary)
Download  ━━━━━━━━━─────   60%  39.4 / 65.7 MiB  4.1 MiB/s  00:06
• Verifying
• Preparing package
• Installing
✓ Updated to 0.9.0-canary.20261110.31
Restart Everywhere.
```

The sample version and progress values illustrate layout; they are not live download evidence.
