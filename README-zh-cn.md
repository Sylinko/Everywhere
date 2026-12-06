<a id="readme-top"></a>

<p align="right"><a href="README.md">English</a> &nbsp;|&nbsp; <strong>简体中文</strong> &nbsp;|&nbsp; <a href="README-ja-jp.md">日本語</a></p>

<div align="center">
  <img src="img/Evy/hero-meadow.jpg" alt="Everywhere 与 Evy" width="960" />

  <h3>既懂你眼前的内容，也能自主完成任务</h3>
  <p>Everywhere 是一个可以随处唤起的桌面 AI Agent<br />围绕当前屏幕、选中文本和文件直接开始对话，借助工具、子代理与计算机操作，解决各类问题</p>

  <p>
    <strong><a href="https://everywhere.sylinko.com/zh/download">下载 Everywhere</a></strong>
    &nbsp;&nbsp;
    <a href="#quick-start">快速开始</a>
    &nbsp;&nbsp;
    <a href="https://github.com/Sylinko/everywhere-mods/blob/main/README.zh-Hans.md">模组生态</a>
    &nbsp;&nbsp;
    <a href="https://everywhere.sylinko.com/zh/docs">官方文档</a>
    &nbsp;&nbsp;
    <a href="https://www.bilibili.com/video/BV1mcxvzfESz">观看演示</a>
  </p>

  <p>支持 Windows、macOS 和 Linux</p>

  <p>
    <a href="https://trendshift.io/repositories/15106" target="_blank"><img src="https://trendshift.io/api/badge/repositories/15106" alt="Sylinko/Everywhere | Trendshift" height="42" /></a>
    <a href="https://www.producthunt.com/products/everywhere?embed=true&utm_source=badge-featured&utm_medium=badge&utm_source=badge-everywhere" target="_blank"><img src="https://api.producthunt.com/widgets/embed-image/v1/featured.svg?post_id=1034853&theme=light&t=1762403775174" alt="Product Hunt" height="42" /></a>
    <a href="https://hellogithub.com/repository/Sylinko/Everywhere" target="_blank"><img src="https://abroad.hellogithub.com/v1/widgets/recommend.svg?rid=0bd4328c24794902bd6097055cda6f36&claim_uid=LNYEf6O9Qv5JeR2" alt="Featured | HelloGitHub" height="42" /></a>
  </p>
</div>

<hr />

<picture>
  <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/9c0e37bb-a992-4f2c-9f01-fbff4fbfc1f3" />
  <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/bec32502-b7a2-45a3-aeb5-0d8c9cfcc901" />
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/9ef68914-8839-4848-a6b1-61fe019adaf0" />
  <img width="100%" alt="在「光的形状」展览网页旁唤出 Everywhere，附上当前页面，询问闭馆时间和预约要求" src="https://github.com/user-attachments/assets/c6c2d4b0-a234-4fbf-8609-cf2a4a6b6d46" />
</picture>

<p align="center">平时安静待在系统托盘，在任何软件里需要时可一键唤出，把眼前的事情直接交给它</p>

<a id="capabilities"></a>

## 核心能力

### 随手唤出，自带眼前上下文

常驻后台不抢焦点，也不用为了问一件事专门切去单独的工作台。无论你正在浏览网页、看视频、逛论坛还是写代码，按下快捷键或划选文字就能就地开聊，省去截屏、复制和反复交代背景的步骤。对于网页等场景，屏幕之外的内容也能看得到。

- **屏幕与控件感知**：结合结构化界面树与局部截图直接读懂当前窗口、选中文本或拖入的文件，保持你的心流状态。
- **划词工具栏与策略引擎**：选中文字，点一下就能翻译、解释或改写。对话里保留了原文，方便你继续追问，或让 Agent 查资料、整理结果。

<p align="center">
  <picture>
    <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/09705ff8-50bf-43f5-b3f5-ddd060c4b285" />
    <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/eae89f49-31b4-4046-8e81-fb35ba652853" />
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/34c12c4c-f5fb-4619-9373-310f26259c12" />
    <img width="100%" alt="在摄影文章中选中「蓝调时刻」，点击「解释/定义」，再追问如何用手机拍出不过曝的夜景" src="https://github.com/user-attachments/assets/23f0c33b-7aea-4e9b-9e70-e62a68ea6323" />
  </picture>
</p>

### 轻巧入口背后，是完整的执行力

- **网页与本地文件**：联网搜索并提取网页正文；按文件名快速定位本地文件，直接读取、检索或修改内容，哪怕直接写一整个项目也不在话下。
- **终端与系统能力**：运行命令行与脚本，读取桌面窗口和界面控件并执行点击、输入与快捷键操作；macOS 下原生支持读写系统提醒事项与日历。
- **Office 文档读写**：内置 **OfficeCLI**，不装 Microsoft Office 也能直接创建、读取和修改 Word、Excel、PowerPoint 文件。
- **长任务与子代理**：支持拆解待办清单、委派子代理和后台任务；遇到信息不足会主动向你确认，对话过长时自动压缩上下文。

<a id="mods"></a>

## 模型、Agent Harness 与模组生态

### 主流模型即插即用

支持开箱即用的 **Everywhere Cloud**，也可自由连接 **OpenAI**、**Anthropic (Claude)**、**Google (Gemini)**、**Mistral**、**DeepSeek**、**Moonshot AI (Kimi)**、**MiniMax**、**Z.ai / 智谱 (GLM)**、**OpenRouter**、**SiliconFlow（硅基流动）**、任意 OpenAI 兼容接口或本地 **Ollama**。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" />
    <source media="(prefers-color-scheme: light)" srcset="https://github.com/user-attachments/assets/ad709003-e4ec-437b-a14e-79f906f5c44d" />
    <img alt="Everywhere 支持的主流大模型提供商" src="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" width="100%" />
  </picture>
</p>

### 桌面级 Agent Harness

Everywhere 没有把代理循环黑盒外包给重型框架，而是基于 `Microsoft.Extensions.AI` 打造了一套面向桌面多模型的自研 **Agent Harness**：

- **多协议原生直连与中途换模**：针对 OpenAI Responses、Anthropic、Gemini（含 Interactions）、Mistral 与 Ollama 编写原生无状态适配器，将各家加密思考签名与工具调用状态持久化；同一段长对话中途切换不同厂商模型时，历史上下文自动做降级兼容，不会因为签名校验断链报错。
- **前缀锁定与长程任务编排**：在单轮对话周期内锁定系统提示词与工具声明前缀以稳定命中 KV Cache，动态信息仅在尾部增量注入；配合自动上下文压缩、待办清单、子代理委派与后台长任务，长链路执行更稳也更省 Token。
- **工具审批边界与开放协议**：宿主层在发送阶段将工具声明与本地可执行委托解耦，默认在写入文件或执行终端前弹窗确认（也支持由独立「帮我批准」AI 助手按上下文把关，或切换为完全访问）；同时原生支持多目录 `SKILL.md` 自动发现与 `Stdio` / `HTTP` / `SSE` MCP 服务。

### 多源开放模组生态

就像在 Minecraft Fabric 或各类游戏里打 Mod 一样，你可以为 Everywhere 按需加装搜索引擎、聊天工具、界面主题或自动化能力——即装即用、随时开关，甚至无需重启客户端！模组社区生态，正在快速发展中，欢迎你随时[加入](https://github.com/Sylinko/everywhere-mods)。

配套 **`Everywhere.Modding.Sdk` 采用 Apache-2.0 许可**，并通过《模组接口附加许可》（见 [EXCEPTIONS](EXCEPTIONS)）豁免开源传染限制，允许社区作者自由选用 **MIT、Apache-2.0 甚至闭源商业协议**发布作品。整个生态也不绑定单一商店，既可以向官方目录投稿争取收录，也能在自己仓库独立发版，或自建签名源供他人订阅：

```mermaid
flowchart LR
  Author(["模组作者"]) -->|"路径 A<br/>提交源码 PR"| Mods["Sylinko/everywhere-mods<br/>社区源码目录"]
  Mods -->|"CI 自动打包并同步"| Registry["everywhere-mod-registry<br/>官方签名源（GitHub / CNB）"]
  Author -->|"路径 B<br/>独立仓库 + mod.json"| Registry
  Author -->|"路径 C<br/>自托管签名 index.json"| Custom["自定义 HTTPS 源<br/>无需官方审核"]
  Registry -->|"默认内置源"| App["Everywhere 客户端"]
  Custom -->|"手动添加源地址"| App
```

- **在应用内直接创作**：启用官方内置模组 **`everywhere.creator`**，即可在 Everywhere 对话框内直接让 AI 帮你生成、构建并测试模组。功能不够？自己来做！
- **浏览与投稿**：前往 [`Sylinko/everywhere-mods`](https://github.com/Sylinko/everywhere-mods/blob/main/README.zh-Hans.md) 查看社区展示、AI 开发提示词与功能许愿池，或前往 [`Sylinko/everywhere-mod-registry`](https://github.com/Sylinko/everywhere-mod-registry) 提交独立仓库模组清单 PR。
- **开发规范**：参阅 [`docs/Modding.md`](docs/Modding.md) 与内置 `everywhere-mod` 技能文档。

<a id="examples"></a>

## 日常使用场景

### 把正在看的网页做成演示稿和备忘录

> 对比一下雨水花园和透水铺装，做成汇报用的 PPT。再把适用场地和维护要点写进 Word 备忘录。

在浏览器里唤出 Everywhere，附上当前网页。它可以把两种方案交给不同的子代理分别调研，再用内置的 OfficeCLI 把对比结果写成 `.pptx` 和 `.docx` 文件，保存到桌面。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/7ed545e9-cdef-4b67-8cd1-b343ffe0ecbb" />
  <img width="100%" alt="Everywhere 分头调研雨水花园和透水铺装，右侧展示生成的「海绵街区」演示稿和调研备忘录" src="https://github.com/user-attachments/assets/d67aeab6-9f06-41fd-8484-ba2c54f51240" />
</picture>

### 将一个生词转为一份周末攻略

> 周末想去南岬玩两天，帮我查几篇游记，把行程整理成清单存到桌面。

读游记时，选中「跳岛游」，点「解释/定义」。如果也想去玩，直接在同一段对话里告诉 Everywhere 你有几天假，让它查查游记，把路线和返程安排整理成一份 Markdown 清单。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/0b8f5565-6146-4bff-8807-76b4360f17bf" />
  <img width="100%" alt="在游记中选中「跳岛游」，接着请 Everywhere 规划周末路线，并将「南岬跳岛清单.md」保存到桌面" src="https://github.com/user-attachments/assets/24255126-3006-421b-b93c-d65f968288be" />
</picture>

### 就地排查报错，执行前先确认

> 项目怎么跑不起来了？别关掉其他服务，动手前先让我看看要执行的命令。

把报错的终端窗口交给 Everywhere。它看出端口 `5173` 已被占用，建议改用 `5174` 启动预览，保留原有服务。在「请求批准」模式下，你可以先检查命令，再选择「允许」或「拒绝」。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/cc2e9f9a-af95-47d9-857e-dc8c60d83c05" />
  <img width="100%" alt="终端提示端口 5173 已被占用，Everywhere 在改用 5174 启动预览前展示 PowerShell 命令并请求批准" src="https://github.com/user-attachments/assets/42c0becc-72cb-4955-8fe1-ed20dfb5bceb" />
</picture>

<a id="quick-start"></a>

## 快速开始

1. **下载安装**：前往[下载页面](https://everywhere.sylinko.com/zh/download)获取平台安装包，或者在 [Releases](https://github.com/Sylinko/Everywhere/releases) 下载所需版本。
2. **连接模型**：按首次引导配置 Everywhere 云服务、自定义 API 服务或本地 Ollama 模型。
3. **呼出并开始**：设定全局快捷键，在任意应用中唤出 Everywhere，选取屏幕内容或拖入文件，直接说出你的需求。
4. **启用工具与模组**：选择支持工具调用的模型，按需开启聊天工具或模组。

完整步骤见[快速开始文档](https://everywhere.sylinko.com/zh/docs/quick-start)。macOS 用户请按系统提示授予辅助功能与屏幕录制权限。

### 系统要求

| 平台 | 最低系统要求 | 安装包形式 |
| --- | --- | --- |
| **Windows** | Windows 10（`10.0.19041.0`+） | x64 安装向导 / 便携 `.zip` |
| **macOS** | macOS Sonoma `14.0`+ | Apple Silicon（`arm64`）/ Intel（`x64`）`.pkg` |
| **Linux** | 针对 Hyprland 适配 | 一键脚本 / DEB / RPM / AUR |

客户端内置简体中文、繁体中文、英语、日语、韩语、德语、法语、西班牙语、葡萄牙语、俄语、意大利语、土耳其语等 12 种界面语言，并支持明暗主题切换。

<a id="evy"></a>

## 认识 Evy

<p align="left">
  <img src="https://github.com/user-attachments/assets/aeba837c-7bca-4acb-9bf8-71f14cce7e50" alt="Evy — Everywhere 看板娘" width="480" />
</p>

**Evy（エブリ）** 是 Everywhere 的 AI 领航员与看板娘伙伴！她好奇心旺盛、温柔可靠，头上别着一枚会发光的渐变 Everywhere 发卡。只要按 [TRADEMARK.md](TRADEMARK.md) 注明出处，非常欢迎大家围绕 Evy 创作同人图、头像、壁纸或视频在社区分享哦~

<details>
<summary>展开查看 Evy 官方人设图</summary>

<br/>
<p align="center">
  <img src="img/Evy/evy-character-sheet.jpg" alt="Evy 官方角色设定图" width="760" />
</p>

</details>

<a id="support"></a>

## 支持 Everywhere

如果 Everywhere 在日常工作里帮到了你，欢迎在页面右上角点亮 **Star**，让更多正在寻找桌面 AI 助手的朋友看到这个项目。

Everywhere 仍在持续打磨与迭代中。如果你愿意支持项目的长期开发与基础服务维护，也欢迎通过 [GitHub Sponsors](https://github.com/sponsors/Sylinko) 或 [爱发电](https://afdian.com/a/DearVa) 赞助我们。

<a id="community"></a>

## 文档、社区与参与贡献

- **官方文档**：[点我查看](https://everywhere.sylinko.com/docs)
- **社区交流**：[Discord](https://discord.gg/5fyg6nE3yn) 或 [QQ 用户群](https://qm.qq.com/cgi-bin/qm/qr?k=wp9aDBBnLc7pYATqT99tB-N2ZP2ETmJC&jump_from=webapi&authKey=97qUJfsQoI70dUNcgBZ0C3HCZeiEn8inLT7pzg8x+KinbQwfIrHFu3dB2+aHMbRD)
- **问题与建议**：[报告 Bug](https://github.com/Sylinko/Everywhere/issues/new?labels=bug&template=bug-report.md) 或 [提出功能建议](https://github.com/Sylinko/Everywhere/issues/new?labels=enhancement&template=feature-request.md)
- **参与开发**：提交 Pull Request 前请先阅读[贡献指南](.github/CONTRIBUTING.md)与[本地构建指南](docs/build.md)。

[![.NET 11][.NET 11]][.NET-url] [![Avalonia][Avalonia]][Avalonia-url]

感谢每一位贡献代码、问题排查、多语言翻译与实用建议的社区伙伴：

<a href="https://github.com/Sylinko/Everywhere/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=Sylinko/Everywhere" alt="Everywhere 贡献者" />
</a>

## 赞助与鸣谢

<a href="https://share.302.ai/5rzmPr"><img src="img/Sponsors/302-ai-zh.jpg" width="600" alt="302.ai 赞助商" /></a>

[302.AI](https://share.302.ai/5rzmPr) 是按用量付费的企业级 AI 资源平台，提供主流模型 API 与开箱即用的在线 AI 应用。

- 感谢 [Certum 中国](https://www.certumcodesign.cn/) 赞助本项目的代码签名证书。

## 许可证

Everywhere 采用 **双重许可（Dual-Licensed）**：遵循 **GNU Affero General Public License v3.0（`AGPL-3.0-only`）**，或向 **Sylinko Inc.** 获取**商业授权许可**：

- **开源许可**：主程序核心源码基于 **GNU AGPLv3（`AGPL-3.0-only`）** 开源，详见 [LICENSE](LICENSE)。
- **商业授权**：如需闭源商业分发、企业定制条款或豁免 AGPLv3 开源义务，请参阅 [LICENSE-COMMERCIAL.md](LICENSE-COMMERCIAL.md) 或发送邮件至 [contact@sylinko.com](mailto:contact@sylinko.com) 联系 **Sylinko Inc.**。
- **模组生态附加许可**：符合开放模组接口及平台完整性边界的独立第三方模组，可依据 GNU AGPLv3 第 7 条《模组接口附加许可》（见 [EXCEPTIONS](EXCEPTIONS)）选用作者自定的协议（含 `MIT`、`Apache-2.0` 或闭源商业协议）发布；Modding SDK、版本与契约包采用 **Apache-2.0** 许可。
- **品牌、视觉资产与吉祥物**：**Sylinko** 与 **Everywhere** 官方品牌标识由 **Sylinko Inc.** 保留所有权利；吉祥物 **Evy**（`img/Evy/**`）版权由 **The Everywhere Authors** / 相应权利人保留（`All Rights Reserved`，支持非商业同人创作），详见 [TRADEMARK.md](TRADEMARK.md)。
- 第三方依赖组件许可证汇总见 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。

## 星标历史

<a href="https://www.star-history.com/?type=date&repos=Sylinko%2FEverywhere">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&theme=dark&legend=top-left" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
  </picture>
</a>

<p align="right"><a href="#readme-top">返回顶部 ↑</a></p>

<!-- MARKDOWN LINKS & IMAGES -->

[.NET 11]: https://img.shields.io/badge/.NET_11-512BD4?style=for-the-badge&logo=dotnet&logoColor=white
[.NET-url]: https://dotnet.microsoft.com/
[Avalonia]: https://img.shields.io/badge/Avalonia-1c2e5f?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB3aWR0aD0iODYiIGhlaWdodD0iODYiIHZpZXdCb3g9IjAgMCA4NiA4NiIgZmlsbD0ibm9uZSIgeG1sbnM9Imh0dHA6Ly93d3cudzMub3JnLzIwMDAvc3ZnIj4KPGcgY2xpcC1wYXRoPSJ1cmwoI2NsaXAwXzU5OV8xMTA3KSI+CjxwYXRoIGQ9Ik03NC44NTM1IDg1LjgyMzFDNzUuMDI2MyA4NS44MjMxIDc1LjE5NTQgODUuODIzMSA3NS4zNjc5IDg1LjgyMzFDODAuNzM0NyA4NS44MjMxIDg1LjE0MzkgODEuODAyNyA4NS43NjE0IDc2LjYwMTlMODUuODM1NyA0MS43NjA0Qzg1LjIyNTUgMTguNTkzMSA2Ni4yNTM3IDAgNDIuOTM5MyAwQzE5LjIzOTkgMCAwLjAyNzcxIDE5LjIxMjIgMC4wMjc3MSA0Mi45MTE2QzAuMDI3NzEgNjYuMzU3MyAxOC44MzA5IDg1LjQxOCA0Mi4xOCA4NS44MjMxSDc0Ljg1MzVaIiBmaWxsPSIjRjlGOUZCIi8+CjxwYXRoIGZpbGwtcnVsZT0iZXZlbm9kZCIgY2xpcC1ydWxlPSJldmVub2RkIiBkPSJNNDMuMDU4NSAxNC42MTQzQzI5LjU1MTMgMTQuNjE0MyAxOC4yNTU1IDI0LjA4MiAxNS40NDU0IDM2Ljc0MzJDMTguMTM1NyAzNy40OTc1IDIwLjEwODcgMzkuOTY3OSAyMC4xMDg3IDQyLjg5OTJDMjAuMTA4NyA0NS44MzA1IDE4LjEzNTcgNDguMzAxIDE1LjQ0NTQgNDkuMDU1MkMxOC4yNTU1IDYxLjcxNjQgMjkuNTUxMyA3MS4xODQyIDQzLjA1ODUgNzEuMTg0MkM0Ny45NzU0IDcxLjE4NDIgNTIuNTk5MyA2OS45Mjk2IDU2LjYyNzYgNjcuNzIzVjcwLjk5MjZINzEuMzQzNVY0NC4wNzE2QzcxLjM1NjkgNDMuNzEzOCA3MS4zNDM1IDQzLjI2MDMgNzEuMzQzNSA0Mi44OTkyQzcxLjM0MzUgMjcuMjc3OSA1OC42Nzk5IDE0LjYxNDMgNDMuMDU4NSAxNC42MTQzWk0yOS41MDk2IDQyLjg5OTJDMjkuNTA5NiAzNS40MTY0IDM1LjU3NTcgMjkuMzUwMyA0My4wNTg1IDI5LjM1MDNDNTAuNTQxNCAyOS4zNTAzIDU2LjYwNzQgMzUuNDE2NCA1Ni42MDc0IDQyLjg5OTJDNTYuNjA3NCA1MC4zODIxIDUwLjU0MTQgNTYuNDQ4MSA0My4wNTg1IDU2LjQ0ODFDMzUuNTc1NyA1Ni40NDgxIDI5LjUwOTYgNTAuMzgyMSAyOS41MDk2IDQyLjg5OTJaIiBmaWxsPSIjMTYxQzJEIi8+CjxwYXRoIGQ9Ik0xOC4xMDUgNDIuODgwNUMxOC4xMDUgNDUuMzgwMyAxNi4wNzg1IDQ3LjQwNjggMTMuNTc4NyA0Ny40MDY4QzExLjA3ODkgNDcuNDA2OCA5LjA1MjM3IDQ1LjM4MDMgOS4wNTIzNyA0Mi44ODA1QzkuMDUyMzcgNDAuMzgwNyAxMS4wNzg5IDM4LjM1NDIgMTMuNTc4NyAzOC4zNTQyQzE2LjA3ODUgMzguMzU0MiAxOC4xMDUgNDAuMzgwNyAxOC4xMDUgNDIuODgwNVoiIGZpbGw9IiMxNjFDMkQiLz4KPC9nPgo8ZGVmcz4KPGNsaXBQYXRoIGlkPSJjbGlwMF81OTlfMTEwNyI+CjxyZWN0IHdpZHRoPSI4NiIgaGVpZ2h0PSI4NiIgZmlsbD0id2hpdGUiLz4KPC9jbGlwUGF0aD4KPC9kZWZzPgo8L3N2Zz4K
[Avalonia-url]: https://avaloniaui.net/
