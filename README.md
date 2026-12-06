<a id="readme-top"></a>

<p align="right"><strong>English</strong> &nbsp;|&nbsp; <a href="README-zh-cn.md">简体中文</a> &nbsp;|&nbsp; <a href="README-ja-jp.md">日本語</a></p>

<div align="center">
  <img src="img/Evy/hero-meadow.jpg" alt="Everywhere with Evy" width="960" />

  <h3>Understands what's on your screen. Carries the work through.</h3>
  <p>Everywhere is a desktop AI agent you can summon anywhere.<br />Start a conversation right from your active window, selected text, or local files — and solve real problems with tools, subagents, and computer actions.</p>

  <p>
    <strong><a href="https://everywhere.sylinko.com/download">Download Everywhere</a></strong>
    &nbsp;&nbsp;
    <a href="#quick-start">Quick Start</a>
    &nbsp;&nbsp;
    <a href="https://github.com/Sylinko/everywhere-mods">Mod Ecosystem</a>
    &nbsp;&nbsp;
    <a href="https://everywhere.sylinko.com/docs">Docs</a>
    &nbsp;&nbsp;
    <a href="https://youtu.be/BGujYa5hbXo">Watch Demo</a>
  </p>

  <p>Available for Windows, macOS, and Linux</p>

  <p>
    <a href="https://trendshift.io/repositories/15106" target="_blank"><img src="https://trendshift.io/api/badge/repositories/15106" alt="Sylinko/Everywhere | Trendshift" height="42" /></a>
    <a href="https://www.producthunt.com/products/everywhere?embed=true&utm_source=badge-featured&utm_medium=badge&utm_source=badge-everywhere" target="_blank"><img src="https://api.producthunt.com/widgets/embed-image/v1/featured.svg?post_id=1034853&theme=light&t=1762403775174" alt="Product Hunt" height="42" /></a>
    <a href="https://hellogithub.com/repository/Sylinko/Everywhere" target="_blank"><img src="https://abroad.hellogithub.com/v1/widgets/recommend.svg?rid=0bd4328c24794902bd6097055cda6f36&claim_uid=LNYEf6O9Qv5JeR2" alt="Featured | HelloGitHub" height="42" /></a>
  </p>
</div>

<hr />

<picture>
  <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/e14ee25d-0225-4633-ad60-e53c433d40d0" />
  <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/47d29819-435b-40d2-aeb4-36577ea6fe2c" />
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/385045a2-8643-47fc-b794-7806948d9364" />
  <img width="100%" alt="Summoning Everywhere alongside an exhibition webpage with the current page attached to ask about closing hours and reservations" src="https://github.com/user-attachments/assets/8db1ec6b-dbba-4c8d-b00d-055a69b69d78" />
</picture>

<p align="center">Sits quietly in your system tray until needed — summon it in any app with one shortcut and hand off what's in front of you</p>

<a id="capabilities"></a>

## Core Capabilities

### Summon in Place, Context Included

Runs lightly in the background without stealing focus or forcing you into a separate workspace for every quick question. Whether you are reading a webpage, watching a video, browsing a forum, or writing code, press your shortcut or select text to start right where you are — no screenshots, copy-pasting, or long setup required. For web pages and supported apps, it can even read content beyond the visible viewport.

- **Screen & UI Awareness**: Combines structured UI trees with targeted screenshots to read the active window, selected text, or attached files while keeping you in flow.
- **Selection Toolbar & Strategy Engine**: Highlight text and click once to translate, explain, or rewrite. Your original selection stays attached in chat so you can follow up, verify facts, or organize results with the agent.

<p align="center">
  <picture>
    <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/5f7b79c8-9fdf-441b-8238-95da8a818709" />
    <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/7fabfcc8-3ab3-4368-ba95-ef11a932cbc1" />
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/dd510c2b-c551-4730-a778-ffaaee265bd4" />
    <img width="100%" alt="Selecting 'blue hour' in a photography article, clicking 'Explain / Define', and following up on shooting well-exposed night photos on a phone" src="https://github.com/user-attachments/assets/087cd0a2-10a9-4ac0-8f34-e33ff87bc44d" />
  </picture>
</p>

### Lightweight Entry, Full Execution Depth

- **Web & Local Files**: Search the web and extract clean article text; locate local files by name (with optional Windows **Everything** integration) to read, search, or edit across files — or build an entire project from scratch.
- **Terminal & System Integration**: Run shell commands and scripts, inspect desktop windows and UI controls, and perform clicks, typing, or shortcuts when needed; on macOS, read and write Reminders and Calendar natively.
- **Native Office Documents**: Built-in **OfficeCLI** creates, inspects, and edits Word, Excel, and PowerPoint files without requiring Microsoft Office.
- **Long Tasks & Subagents**: Break work into todo lists, delegate subtasks to subagents and background jobs, ask clarifying questions when details are missing, and compact long conversations automatically.

<a id="mods"></a>

## Models, Agent Harness &amp; Mod Ecosystem

### Leading Models, Ready Out of the Box

Use **Everywhere Cloud** out of the box, or connect **OpenAI**, **Anthropic (Claude)**, **Google (Gemini)**, **Mistral**, **DeepSeek**, **Moonshot AI (Kimi)**, **MiniMax**, **Z.ai / Zhipu (GLM)**, **OpenRouter**, **SiliconFlow**, any OpenAI-compatible endpoint, or local **Ollama**.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" />
    <source media="(prefers-color-scheme: light)" srcset="https://github.com/user-attachments/assets/ad709003-e4ec-437b-a14e-79f906f5c44d" />
    <img alt="Supported AI model providers in Everywhere" src="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" width="100%" />
  </picture>
</p>

### Desktop-Grade Agent Harness

Rather than wrapping a heavy black-box framework, Everywhere ships a purpose-built **Agent Harness** directly on `Microsoft.Extensions.AI`:

- **Native Multi-Protocol Adapters & Mid-Chat Switching**: Stateless wire adapters for OpenAI Responses, Anthropic, Gemini (including Interactions), Mistral, and Ollama persist encrypted thinking signatures and tool records per turn — switch providers mid-conversation without breaking historical tool chains.
- **Prefix Locking & Long-Horizon Orchestration**: Locks the system prompt and tool declaration prefix per conversation epoch for reliable KV cache hits while appending dynamic state cleanly at the tail; pairs with automatic context compaction, todo tracking, subagents, and background jobs.
- **Decoupled Tool Approval & Open Protocols**: Separates schema declarations from executable host delegates, asking before writing files or running commands by default (or delegating checks to an AI approval reviewer, or enabling full access); natively discovers local `SKILL.md` skills across standard tool directories and connects `Stdio`, `HTTP`, and `SSE` MCP servers.

### Open Multi-Source Mod Ecosystem

Just like modding **Minecraft (Fabric)** or your favorite PC games, you can snap new search engines, chat tools, themes, or automations into Everywhere — install, toggle on, and disable on the fly without even restarting the app. The community ecosystem is growing quickly; [join us](https://github.com/Sylinko/everywhere-mods).

`Everywhere.Modding.Sdk` is licensed under **Apache-2.0**, and Everywhere's **Mod Interface Additional Permission** ([EXCEPTIONS](EXCEPTIONS)) lets third-party authors release compliant mods under **MIT, Apache-2.0, or commercial terms**. Distribution is never locked to one store: submit to the official catalog, ship from your own repository, or host a self-signed feed:

```mermaid
flowchart LR
  Author(["Mod Author"]) -->|"Path A<br/>Source PR"| Mods["Sylinko/everywhere-mods<br/>Community Source Catalog"]
  Mods -->|"CI builds & syncs"| Registry["everywhere-mod-registry<br/>Official Signed Feed (GitHub / CNB)"]
  Author -->|"Path B<br/>Own Repo + mod.json"| Registry
  Author -->|"Path C<br/>Self-hosted signed index.json"| Custom["Custom HTTPS Feed<br/>No Review Needed"]
  Registry -->|"Default built-in feed"| App["Everywhere App"]
  Custom -->|"Add source URL"| App
```

- **Build mods inside Everywhere**: Enable the built-in **`everywhere.creator`** mod and let AI scaffold, build, and test new mods right inside chat. Missing a feature? Build it yourself!
- **Browse or contribute**: Visit [`Sylinko/everywhere-mods`](https://github.com/Sylinko/everywhere-mods) for community mods, AI starter prompts, and the wishlist, or open a `mod.json` PR on [`Sylinko/everywhere-mod-registry`](https://github.com/Sylinko/everywhere-mod-registry).
- **Developer specs**: Read [`docs/Modding.md`](docs/Modding.md) and the built-in `everywhere-mod` skill documentation.

<a id="examples"></a>

## Everyday Scenarios

### Turn an Open Webpage into Slides and a Briefing Memo

> Compare rain gardens and permeable pavement and build a presentation deck, plus a Word memo covering suitable sites and maintenance notes.

Summon Everywhere in your browser with the active page attached. It splits both approaches across parallel research subagents, then calls built-in OfficeCLI to write formatted `.pptx` slides and a `.docx` memo directly to your desktop.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/9629419f-b6a4-4570-bb86-35504bdc0ef7" />
  <img width="100%" alt="Everywhere researching rain gardens and permeable pavement in parallel, with the generated presentation slides and research memo beside it" src="https://github.com/user-attachments/assets/90bd2ca9-b3a5-4ae1-9a2a-4e3e9c8adf2e" />
</picture>

### Turn an Unfamiliar Term into a Weekend Itinerary

> I want a two-day trip to South Cape this weekend — check a few travelogues and save a route checklist to my desktop.

While reading a travel post, highlight "island hopping" and click **Explain / Define**. Decided to go? Stay in the same bubble, tell Everywhere how many days you have, and let it compare guides and save a ready-to-pack Markdown checklist.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/d46b8246-59af-4023-b913-f11b65ab843b" />
  <img width="100%" alt="Selecting 'island hopping' in a travel article, asking Everywhere to plan a weekend route, and saving a Markdown checklist to the desktop" src="https://github.com/user-attachments/assets/39736ad4-c68a-45e3-af8d-f4e4d1e212c0" />
</picture>

### Troubleshoot On the Spot, Confirm Before Execution

> Why won't the dev server start? Leave other running services untouched, and show me the command before running anything.

Hand the failing terminal window to Everywhere. It spots that port `5173` is already bound and suggests starting preview on `5174` without killing existing processes. In **Ask for approval** mode, you review the exact command before clicking **Allow** or **Deny**.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/92c2adce-496f-4694-b83f-68c5cfa45b7b" />
  <img width="100%" alt="Terminal showing port 5173 in use while Everywhere previews a PowerShell command for port 5174 and waits for approval" src="https://github.com/user-attachments/assets/bb77f06a-1dc6-4370-8924-5dfc544fb652" />
</picture>

<a id="quick-start"></a>

## Quick Start

1. **Install Everywhere**: Grab an installer from the [Download Page](https://everywhere.sylinko.com/download) or [GitHub Releases](https://github.com/Sylinko/Everywhere/releases).
2. **Connect a model**: Follow first-run setup to choose Everywhere Cloud, your own API endpoint, or local Ollama.
3. **Summon and start**: Set your global shortcut, invoke Everywhere inside any app, attach on-screen context or files, and describe what you want done.
4. **Enable tools or mods**: Pick a tool-capable model and turn on the chat tools or mods you need.

See the [Quick Start Guide](https://everywhere.sylinko.com/docs/quick-start) for details. On macOS, grant Accessibility and Screen Recording permissions when prompted.

### System Requirements

| Platform | Minimum Requirement | Installation Options |
| --- | --- | --- |
| **Windows** | Windows 10 (`10.0.19041.0`+) | x64 Installer / Portable `.zip` |
| **macOS** | macOS Sonoma `14.0`+ | Apple Silicon (`arm64`) / Intel (`x64`) `.pkg` |
| **Linux** | Adapted for Hyprland | One-line script / DEB / RPM / AUR |

Includes 12 built-in interface languages (English, Simplified Chinese, Traditional Chinese, Japanese, Korean, German, French, Spanish, Portuguese, Russian, Italian, Turkish) with light and dark themes.

<a id="evy"></a>

## Meet Evy

<p align="left">
  <img src="https://github.com/user-attachments/assets/aeba837c-7bca-4acb-9bf8-71f14cce7e50" alt="Evy — Everywhere Mascot" width="480" />
</p>

**Evy (エブリ)** is Everywhere's AI navigator and mascot — curious, dependable, and always wearing her glowing gradient Everywhere hairclip. Community fan art, avatars, wallpapers, videos, and showcases crediting **Evy (Everywhere)** are warmly welcome under [TRADEMARK.md](TRADEMARK.md).

<details>
<summary>Open Evy official character sheet</summary>

<br/>
<p align="center">
  <img src="img/Evy/evy-character-sheet.jpg" alt="Evy Official Character Design Sheet" width="760" />
</p>

</details>

<a id="support"></a>

## Support Everywhere

If Everywhere helps in your daily workflow, a **Star** in the top-right corner helps more people looking for a capable desktop AI agent discover the project.

Everywhere is under active development. If you'd like to back ongoing engineering and infrastructure, you can also support us via [GitHub Sponsors](https://github.com/sponsors/Sylinko) or [Afdian](https://afdian.com/a/DearVa).

<a id="community"></a>

## Documentation, Community &amp; Contributing

- **Documentation**: [everywhere.sylinko.com/docs](https://everywhere.sylinko.com/docs)
- **Community**: [Discord](https://discord.gg/5fyg6nE3yn) or [QQ User Group](https://qm.qq.com/cgi-bin/qm/qr?k=wp9aDBBnLc7pYATqT99tB-N2ZP2ETmJC&jump_from=webapi&authKey=97qUJfsQoI70dUNcgBZ0C3HCZeiEn8inLT7pzg8x+KinbQwfIrHFu3dB2+aHMbRD)
- **Feedback**: [Report a Bug](https://github.com/Sylinko/Everywhere/issues/new?labels=bug&template=bug-report.md) or [Request a Feature](https://github.com/Sylinko/Everywhere/issues/new?labels=enhancement&template=feature-request.md)
- **Contributing**: Read [CONTRIBUTING.md](.github/CONTRIBUTING.md) and the [Build Guide](docs/build.md) before opening a pull request.

[![.NET 11][.NET 11]][.NET-url] [![Avalonia][Avalonia]][Avalonia-url]

Thanks to everyone who has contributed code, fixes, translations, and ideas:

<a href="https://github.com/Sylinko/Everywhere/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=Sylinko/Everywhere" alt="Everywhere Contributors" />
</a>

## Sponsors &amp; Acknowledgements

<a href="https://share.302.ai/5rzmPr"><img src="img/Sponsors/302-ai-en.jpg" width="600" alt="302.ai Sponsor" /></a>

[302.AI](https://share.302.ai/5rzmPr) is a pay-as-you-go enterprise AI hub offering unified model APIs and ready-to-use AI applications.

- Code signing certificate generously sponsored by [Certum China](https://www.certumcodesign.cn/).

## License

Everywhere is **dual-licensed** under **GNU Affero General Public License v3.0 (`AGPL-3.0-only`)** and a **Commercial License** from **Sylinko Inc.**:

- **Open-Source License**: Core application source code is licensed under **GNU AGPLv3 (`AGPL-3.0-only`)** — see [LICENSE](LICENSE).
- **Commercial License**: For closed-source distribution, hosted commercial deployments without AGPLv3 disclosure obligations, or enterprise terms, see [LICENSE-COMMERCIAL.md](LICENSE-COMMERCIAL.md) or email [contact@sylinko.com](mailto:contact@sylinko.com).
- **Mod Ecosystem Permission**: Independent third-party mods complying with the documented mod interface and platform integrity boundaries may be distributed under any license chosen by their authors under AGPLv3 Section 7 ([EXCEPTIONS](EXCEPTIONS)); `Everywhere.Modding.Sdk`, versioning, and contract packages use **Apache-2.0**.
- **Brand, Artwork &amp; Mascot**: Official **Sylinko** and **Everywhere** brand marks are reserved by **Sylinko Inc.**; mascot character **Evy** (`img/Evy/**`) is retained by **The Everywhere Authors** / applicable rights holders (`All Rights Reserved`, with non-commercial fan art welcome) — see [TRADEMARK.md](TRADEMARK.md).
- Third-party notices are listed in [ThirdPartyNotices.txt](ThirdPartyNotices.txt).

## Star History

<a href="https://www.star-history.com/?type=date&repos=Sylinko%2FEverywhere">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&theme=dark&legend=top-left" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
  </picture>
</a>

<p align="right"><a href="#readme-top">Back to top ↑</a></p>

<!-- MARKDOWN LINKS & IMAGES -->

[.NET 11]: https://img.shields.io/badge/.NET_11-512BD4?style=for-the-badge&logo=dotnet&logoColor=white
[.NET-url]: https://dotnet.microsoft.com/
[Avalonia]: https://img.shields.io/badge/Avalonia-1c2e5f?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB3aWR0aD0iODYiIGhlaWdodD0iODYiIHZpZXdCb3g9IjAgMCA4NiA4NiIgZmlsbD0ibm9uZSIgeG1sbnM9Imh0dHA6Ly93d3cudzMub3JnLzIwMDAvc3ZnIj4KPGcgY2xpcC1wYXRoPSJ1cmwoI2NsaXAwXzU5OV8xMTA3KSI+CjxwYXRoIGQ9Ik03NC44NTM1IDg1LjgyMzFDNzUuMDI2MyA4NS44MjMxIDc1LjE5NTQgODUuODIzMSA3NS4zNjc5IDg1LjgyMzFDODAuNzM0NyA4NS44MjMxIDg1LjE0MzkgODEuODAyNyA4NS43NjE0IDc2LjYwMTlMODUuODM1NyA0MS43NjA0Qzg1LjIyNTUgMTguNTkzMSA2Ni4yNTM3IDAgNDIuOTM5MyAwQzE5LjIzOTkgMCAwLjAyNzcxIDE5LjIxMjIgMC4wMjc3MSA0Mi45MTE2QzAuMDI3NzEgNjYuMzU3MyAxOC44MzA5IDg1LjQxOCA0Mi4xOCA4NS44MjMxSDc0Ljg1MzVaIiBmaWxsPSIjRjlGOUZCIi8+CjxwYXRoIGZpbGwtcnVsZT0iZXZlbm9kZCIgY2xpcC1ydWxlPSJldmVub2RkIiBkPSJNNDMuMDU4NSAxNC42MTQzQzI5LjU1MTMgMTQuNjE0MyAxOC4yNTU1IDI0LjA4MiAxNS40NDU0IDM2Ljc0MzJDMTguMTM1NyAzNy40OTc1IDIwLjEwODcgMzkuOTY3OSAyMC4xMDg3IDQyLjg5OTJDMjAuMTA4NyA0NS44MzA1IDE4LjEzNTcgNDguMzAxIDE1LjQ0NTQgNDkuMDU1MkMxOC4yNTU1IDYxLjcxNjQgMjkuNTUxMyA3MS4xODQyIDQzLjA1ODUgNzEuMTg0MkM0Ny45NzU0IDcxLjE4NDIgNTIuNTk5MyA2OS45Mjk2IDU2LjYyNzYgNjcuNzIzVjcwLjk5MjZINzEuMzQzNVY0NC4wNzE2QzcxLjM1NjkgNDMuNzEzOCA3MS4zNDM1IDQzLjI2MDMgNzEuMzQzNSA0Mi44OTkyQzcxLjM0MzUgMjcuMjc3OSA1OC42Nzk5IDE0LjYxNDMgNDMuMDU4NSAxNC42MTQzWk0yOS41MDk2IDQyLjg5OTJDMjkuNTA5NiAzNS40MTY0IDM1LjU3NTcgMjkuMzUwMyA0My4wNTg1IDI5LjM1MDNDNTAuNTQxNCAyOS4zNTAzIDU2LjYwNzQgMzUuNDE2NCA1Ni42MDc0IDQyLjg5OTJDNTYuNjA3NCA1MC4zODIxIDUwLjU0MTQgNTYuNDQ4MSA0My4wNTg1IDU2LjQ0ODFDMzUuNTc1NyA1Ni40NDgxIDI5LjUwOTYgNTAuMzgyMSAyOS41MDk2IDQyLjg5OTJaIiBmaWxsPSIjMTYxQzJEIi8+CjxwYXRoIGQ9Ik0xOC4xMDUgNDIuODgwNUMxOC4xMDUgNDUuMzgwMyAxNi4wNzg1IDQ3LjQwNjggMTMuNTc4NyA0Ny40MDY4QzExLjA3ODkgNDcuNDA2OCA5LjA1MjM3IDQ1LjM4MDMgOS4wNTIzNyA0Mi44ODA1QzkuMDUyMzcgNDAuMzgwNyAxMS4wNzg5IDM4LjM1NDIgMTMuNTc4NyAzOC4zNTQyQzE2LjA3ODUgMzguMzU0MiAxOC4xMDUgNDAuMzgwNyAxOC4xMDUgNDIuODgwNVoiIGZpbGw9IiMxNjFDMkQiLz4KPC9nPgo8ZGVmcz4KPGNsaXBQYXRoIGlkPSJjbGlwMF81OTlfMTEwNyI+CjxyZWN0IHdpZHRoPSI4NiIgaGVpZ2h0PSI4NiIgZmlsbD0id2hpdGUiLz4KPC9jbGlwUGF0aD4KPC9kZWZzPgo8L3N2Zz4K
[Avalonia-url]: https://avaloniaui.net/
