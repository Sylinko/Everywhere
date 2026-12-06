<a id="readme-top"></a>

<p align="right"><a href="README.md">English</a> &nbsp;|&nbsp; <a href="README-zh-cn.md">简体中文</a> &nbsp;|&nbsp; <strong>日本語</strong></p>

<div align="center">
  <img src="img/Evy/hero-meadow.jpg" alt="Everywhere と Evy" width="960" />

  <h3>目の前の文脈を読み取り、タスクの完遂まで自律的に動く</h3>
  <p>Everywhere は、いつでも呼び出せるデスクトップ AI Agent。<br />開いている画面・選択テキスト・ファイルからそのまま対話を始め、ツールや PC 操作で作業を片付けます。</p>

  <p>
    <strong><a href="https://everywhere.sylinko.com/download">Everywhere をダウンロード</a></strong>
    &nbsp;&nbsp;
    <a href="#quick-start">クイックスタート</a>
    &nbsp;&nbsp;
    <a href="https://github.com/Sylinko/everywhere-mods">Mod エコシステム</a>
    &nbsp;&nbsp;
    <a href="https://everywhere.sylinko.com/docs">公式ドキュメント</a>
    &nbsp;&nbsp;
    <a href="https://youtu.be/BGujYa5hbXo">デモを観る</a>
  </p>

  <p>Windows・macOS・Linux に対応</p>

  <p>
    <a href="https://trendshift.io/repositories/15106" target="_blank"><img src="https://trendshift.io/api/badge/repositories/15106" alt="Sylinko/Everywhere | Trendshift" height="42" /></a>
    <a href="https://www.producthunt.com/products/everywhere?embed=true&utm_source=badge-featured&utm_medium=badge&utm_source=badge-everywhere" target="_blank"><img src="https://api.producthunt.com/widgets/embed-image/v1/featured.svg?post_id=1034853&theme=light&t=1762403775174" alt="Product Hunt" height="42" /></a>
    <a href="https://hellogithub.com/repository/Sylinko/Everywhere" target="_blank"><img src="https://abroad.hellogithub.com/v1/widgets/recommend.svg?rid=0bd4328c24794902bd6097055cda6f36&claim_uid=LNYEf6O9Qv5JeR2" alt="Featured | HelloGitHub" height="42" /></a>
  </p>
</div>

<hr />

<picture>
  <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/9e4ca91f-d41b-4df4-9917-bec8dd883d70" />
  <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/0855b5a2-b0fc-4bf8-b106-dad0c81b7c00" />
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/3a30b45f-f83a-4f63-a811-1b493358b68b" />
  <img width="100%" alt="「光のかたち」展の Web ページを開いたまま Everywhere を呼び出し、現在のページを添付して閉館時間と予約要否を尋ねる画面" src="https://github.com/user-attachments/assets/98656cf0-1111-49cc-b3d6-22e06df012e9" />
</picture>

<p align="center">普段はシステムトレイに静かに常駐し、必要なときだけ任意のアプリ上でサッと開いて目の前の作業を任せられます</p>

<a id="capabilities"></a>

## 主な機能

### その場で呼び出し、いまの文脈をそのまま共有

バックグラウンドで軽やかに待機し、ちょっとした質問のために別ウィンドウへ作業を切り替える必要はありません。Web 閲覧中でも、動画視聴やフォーラム巡回、コーディング中でも、ショートカットひとつやテキスト選択からそのまま対話を始められます。Web ページなどでは、画面に映っていないスクロール領域の内容まで読み取れます。

- **画面と UI 要素の認識**：構造化された UI ツリーと局所スクリーンショットを組み合わせ、開いているウィンドウ・選択文字・添付ファイルをそのまま理解し、思考の流れを止めません。
- **選択ツールバーと戦略エンジン**：テキストを選ぶだけで翻訳・解説・リライトがすぐに行えます。元の選択箇所もチャットに引き継がれるため、そのまま深掘り質問や調査・整理へ移れます。

<p align="center">
  <picture>
    <source media="(prefers-reduced-motion: reduce) and (prefers-color-scheme:dark)" srcset="https://github.com/user-attachments/assets/4fdfea59-f80f-4d0c-9102-7827b95eebb5" />
    <source media="(prefers-reduced-motion: reduce)" srcset="https://github.com/user-attachments/assets/f69b0ec2-8c11-4214-8901-d98f4d8b8aaf" />
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/f91e964f-cc71-4b23-8d09-47df89a7a24e" />
    <img width="100%" alt="写真の解説記事で「ブルーアワー」を選択して「説明/定義」をクリックし、続けてスマホで白飛びせずに夜景を撮るコツを質問する流れ" src="https://github.com/user-attachments/assets/43010ca2-5820-4b04-97dd-ed22158f1600" />
  </picture>
</p>

### 軽快な入り口、本格的な実行力

- **Web 検索とローカルファイル**：Web 検索や本文抽出に加え、ファイル名からローカルファイルを即座に見つけ出し（Windows では Everything 連携に対応）、閲覧・検索・編集からプロジェクト丸ごとの作成までこなします。
- **ターミナルと OS 連携**：コマンドやスクリプトの実行、デスクトップウィンドウや UI コントロールの読み取り、必要に応じたクリック・入力・ショートカット送信を実行。macOS ではリマインダーやカレンダーの読み書きにもネイティブ対応します。
- **Office ドキュメント操作**：内蔵の **OfficeCLI** により、Microsoft Office がなくても Word・Excel・PowerPoint ファイルを直接作成・解析・編集できます。
- **長期タスクとサブエージェント**：ToDo リストでの計画立案、サブエージェントやバックグラウンドジョブへの委任、不足情報の確認質問、長い会話の自動要約圧縮に対応します。

<a id="mods"></a>

## モデル・Agent Harness・Mod エコシステム

### 主要モデルをすぐに利用可能

すぐ使える **Everywhere Cloud** に加え、**OpenAI**、**Anthropic (Claude)**、**Google (Gemini)**、**Mistral**、**DeepSeek**、**Moonshot AI (Kimi)**、**MiniMax**、**Z.ai / Zhipu (GLM)**、**OpenRouter**、**SiliconFlow**、任意の OpenAI 互換 API、ローカルの **Ollama** へ自由に切り替えられます。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" />
    <source media="(prefers-color-scheme: light)" srcset="https://github.com/user-attachments/assets/ad709003-e4ec-437b-a14e-79f906f5c44d" />
    <img alt="Everywhere が対応する主なモデルプロバイダー" src="https://github.com/user-attachments/assets/918f515f-abf0-4265-9f0d-89eed7686264" width="100%" />
  </picture>
</p>

### デスクトップ特化の Agent Harness

重量級の外部フレームワークに頼らず、`Microsoft.Extensions.AI` 上にデスクトップ環境向けの軽量な **Agent Harness** を自社設計しました。

- **マルチプロトコル直結と会話途中のモデル切替**：OpenAI Responses、Anthropic、Gemini（Interactions API を含む）、Mistral、Ollama 向けのステートレスアダプターを備え、思考署名やツール呼び出し履歴を保持。長い会話の途中で別プロバイダーへ切り替えても履歴の整合性が崩れません。
- **プレフィックス固定と長期タスク制御**：会話エポックごとにシステムプロンプトとツール宣言の先頭部分を固定して KV キャッシュを安定させ、変化する状態だけを末尾へ追記。自動圧縮・ToDo 管理・サブエージェント・バックグラウンド実行で長い作業も確実に完走します。
- **承認境界の分離とオープンプロトコル**：ツール宣言と実行処理をホスト側で分離し、ファイル編集やコマンド実行前には既定で確認を求めます（AI 承認アシスタントによる自動判定やフルアクセスへの切替も可能）。各ツール規約に沿った `SKILL.md` の自動検出や `Stdio`・`HTTP`・`SSE` の MCP サーバーにもネイティブ対応しています。

### マルチソース対応のオープンな Mod エコシステム

Minecraft（Fabric）や PC ゲームの Mod のように、検索エンジン・チャットツール・テーマ・自動化機能を必要に応じて追加できます。有効化・無効化は即座に反映され、アプリの再起動すら不要です。コミュニティも拡大中です——ぜひ[ご参加ください](https://github.com/Sylinko/everywhere-mods)。

`Everywhere.Modding.Sdk` は **Apache-2.0** で公開されており、[EXCEPTIONS](EXCEPTIONS) の追加許諾により、仕様に準拠したサードパーティ製 Mod は **MIT・Apache-2.0・商用ライセンス**のいずれでも配布できます。公開先もひとつに縛られず、公式カタログへの投稿、独自リポジトリでのリリース、自社署名フィードのホスティングから選べます。

```mermaid
flowchart LR
  Author(["Mod 作者"]) -->|"ルート A<br/>ソース PR を投稿"| Mods["Sylinko/everywhere-mods<br/>コミュニティソース集"]
  Mods -->|"CI 自動ビルド・同期"| Registry["everywhere-mod-registry<br/>公式署名フィード (GitHub / CNB)"]
  Author -->|"ルート B<br/>独自リポ + mod.json PR"| Registry
  Author -->|"ルート C<br/>自社署名 index.json"| Custom["独自 HTTPS フィード<br/>審査不要"]
  Registry -->|"標準内蔵ストア"| App["Everywhere 本体"]
  Custom -->|"URL を手動追加"| App
```

- **アプリ内で Mod を作成**：組み込みの公式 Mod **`everywhere.creator`** を有効にすれば、チャットから AI に雛形生成・ビルド・動作確認まで任せられます。欲しい機能がないなら、自分で作ってみませんか！
- **Mod を探す・投稿する**：ソース集やスタータープロンプト、要望ウィッシュリストは [`Sylinko/everywhere-mods`](https://github.com/Sylinko/everywhere-mods)、独立リポジトリからの `mod.json` 登録 PR は [`Sylinko/everywhere-mod-registry`](https://github.com/Sylinko/everywhere-mod-registry) をご覧ください。
- **開発ガイド**：[`docs/Modding.md`](docs/Modding.md) および内蔵 `everywhere-mod` スキル仕様書を参照してください。

<a id="examples"></a>

## 日常の活用シーン

### 見ている Web ページから発表スライドと調査メモを作る

> レインガーデン（雨庭）と透水性舗装を比較して発表用の PPT を作り、適用場所とメンテナンス要点を Word の調査メモにまとめて。

ブラウザ上でそのまま Everywhere を呼び出して現在のページを渡し、2 つの手法を別々のサブエージェントで並列調査。最後に内蔵 OfficeCLI で `.pptx` スライドと `.docx` メモを整え、デスクトップへ保存します。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/34d51564-6c79-4f4d-80d4-be980d93011c" />
  <img width="100%" alt="レインガーデンと透水性舗装を並列調査し、生成された発表スライドと調査メモを並べて表示する画面" src="https://github.com/user-attachments/assets/af7f19a8-15dc-4636-b2c6-2e94d9c48b2a" />
</picture>

### 気になった言葉から、そのまま週末の旅行プランへ

> 今週末に南岬へ 1 泊 2 日で行きたい。旅行記をいくつか調べて、移動ルートをチェックリストにしてデスクトップへ保存して。

旅行記を読んでいて見かけた「アイランドホッピング」を選択し、「説明／定義」をクリック。行ってみたくなったら同じ吹き出しのまま休暇日数を伝えるだけで、他の体験記も調べ上げてルートと復路入りの Markdown リストを書き出してくれます。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/5b2531e5-1413-4a1a-a352-8aa1c4ea4b46" />
  <img width="100%" alt="旅行記事の「島めぐり」を選択後、そのまま週末ルート案と Markdown チェックリストを作成・保存する画面" src="https://github.com/user-attachments/assets/40a898bd-53c4-4ba3-ad1b-2a51be4f0a1c" />
</picture>

### エラーをその場で診断し、実行前にコマンドを確認

> なぜ開発サーバーが立ち上がらないのか調べて。動いている別サービスは止めずに、何か実行する前にコマンドを見せて。

エラーが出ているターミナル画面をそのまま Everywhere に渡すと、ポート `5173` の競合を見抜いて既存プロセスを止めずに `5174` での起動を提案。「承認を求める」モードなら、実行予定のコマンドを確認してから「許可」または「拒否」を選べます。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://github.com/user-attachments/assets/f98d5925-14e7-4f15-abe7-d1e687266ba0" />
  <img width="100%" alt="ポート 5173 の使用中エラーに対し、5174 でプレビューを起動する PowerShell コマンドを提示して承認を待つ画面" src="https://github.com/user-attachments/assets/0254082c-26ca-4d2e-aa08-49d3ee44a9e5" />
</picture>

<a id="quick-start"></a>

## クイックスタート

1. **インストール**：[ダウンロードページ](https://everywhere.sylinko.com/download) または [GitHub Releases](https://github.com/Sylinko/Everywhere/releases) からインストーラーを取得します。
2. **モデルを接続**：初回セットアップに沿って Everywhere Cloud、独自の API エンドポイント、またはローカルの Ollama を選びます。
3. **呼び出して開始**：グローバルショートカットを設定し、任意のアプリ上で Everywhere を開いて画面の文脈やファイルを渡し、やりたいことを伝えます。
4. **ツールや Mod を有効化**：ツール呼び出し対応モデルを選び、使いたいチャットツールや Mod をオンにします。

詳しい手順は[クイックスタートガイド](https://everywhere.sylinko.com/docs/quick-start)をご覧ください。macOS では案内に従い「アクセシビリティ」と「画面収録」権限を許可してください。

### 動作要件

| プラットフォーム | 最小要件 | 提供形式 |
| --- | --- | --- |
| **Windows** | Windows 10（`10.0.19041.0` 以上） | x64 インストーラー / ポータブル `.zip` |
| **macOS** | macOS Sonoma `14.0` 以上 | Apple Silicon（`arm64`）/ Intel（`x64`）`.pkg` |
| **Linux** | Hyprland 環境向けに最適化 | ワンラインスクリプト / DEB / RPM / AUR |

日本語・英語・簡体字中国語・繁体字中国語・韓国語・ドイツ語・フランス語・スペイン語・ポルトガル語・ロシア語・イタリア語・トルコ語の 12 言語 UI とライト／ダークテーマに対応しています。

<a id="evy"></a>

## Evy について

<p align="left">
  <img src="https://github.com/user-attachments/assets/aeba837c-7bca-4acb-9bf8-71f14cce7e50" alt="Evy — Everywhere 公式マスコット" width="480" />
</p>

**エブリ（Evy）** は Everywhere の AI ナビゲーター兼看板娘！好奇心旺盛で頼れるパートナーで、頭には光るグラデーションの Everywhere ヘアピンをつけています。[TRADEMARK.md](TRADEMARK.md) に沿ってクレジットを明記いただければ、非商用のファンアート・アイコン・壁紙・動画などの制作とコミュニティへのシェアを大歓迎します。

<details>
<summary>Evy 公式キャラクター設定画を見る</summary>

<br/>
<p align="center">
  <img src="img/Evy/evy-character-sheet.jpg" alt="Evy 公式キャラクターデザインシート" width="760" />
</p>

</details>

<a id="support"></a>

## Everywhere を応援する

日々の作業で Everywhere が役に立ったら、右上の **Star** を押していただけると、同じようなデスクトップ AI エージェントを探している人にも届きやすくなります。

Everywhere は現在も活発に開発を進めています。継続的な開発やインフラ維持を支援いただける場合は、[GitHub Sponsors](https://github.com/sponsors/Sylinko) または [Afdian（愛発電）](https://afdian.com/a/DearVa) からのサポートもぜひご検討ください。

<a id="community"></a>

## ドキュメント・コミュニティ・開発への参加

- **公式ドキュメント**：[everywhere.sylinko.com/docs](https://everywhere.sylinko.com/docs)
- **コミュニティ**：[Discord](https://discord.gg/5fyg6nE3yn) または [QQ ユーザーグループ](https://qm.qq.com/cgi-bin/qm/qr?k=wp9aDBBnLc7pYATqT99tB-N2ZP2ETmJC&jump_from=webapi&authKey=97qUJfsQoI70dUNcgBZ0C3HCZeiEn8inLT7pzg8x+KinbQwfIrHFu3dB2+aHMbRD)
- **フィードバック**：[バグを報告する](https://github.com/Sylinko/Everywhere/issues/new?labels=bug&template=bug-report.md) または [機能をリクエストする](https://github.com/Sylinko/Everywhere/issues/new?labels=enhancement&template=feature-request.md)
- **コントリビュート**：Pull Request を送る前に [CONTRIBUTING.md](.github/CONTRIBUTING.md) と[ローカルビルドガイド](docs/build.md)をご確認ください。

[![.NET 11][.NET 11]][.NET-url] [![Avalonia][Avalonia]][Avalonia-url]

コード貢献、不具合報告、翻訳、アイデアをお寄せいただいたすべての皆さまに感謝します：

<a href="https://github.com/Sylinko/Everywhere/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=Sylinko/Everywhere" alt="Everywhere コントリビューター一覧" />
</a>

## スポンサー・謝辞

<a href="https://share.302.ai/5rzmPr"><img src="img/Sponsors/302-ai-en.jpg" width="600" alt="302.ai スポンサー" /></a>

[302.AI](https://share.302.ai/5rzmPr) は、主要モデルの統合 API とすぐ使える AI アプリケーションを提供する従量課金制のエンタープライズ AI プラットフォームです。

- コード署名証明書は [Certum 中国](https://www.certumcodesign.cn/) 様よりご支援いただきました。

## ライセンス

Everywhere は **GNU Affero General Public License v3.0（`AGPL-3.0-only`）** と **Sylinko Inc.** が提供する**商用ライセンス**の**デュアルライセンス**です：

- **オープンソースライセンス**：本体ソースコードは **GNU AGPLv3（`AGPL-3.0-only`）** のもとで公開されています（詳細は [LICENSE](LICENSE)）。
- **商用ライセンス**：クローズドソース配布や AGPLv3 開示義務を伴わない商用ホスティング、エンタープライズ契約については [LICENSE-COMMERCIAL.md](LICENSE-COMMERCIAL.md) をご覧いただくか [contact@sylinko.com](mailto:contact@sylinko.com) までお問い合わせください。
- **Mod エコシステム追加許諾**：公開 Mod インターフェースおよび整合性境界を満たすサードパーティ製 Mod は、AGPLv3 第 7 条の追加許諾（[EXCEPTIONS](EXCEPTIONS)）により、`MIT`・`Apache-2.0`・商用ライセンスなど任意のライセンスで配布できます。`Everywhere.Modding.Sdk` 等は **Apache-2.0** です。
- **ブランド・アートワーク・マスコット**：**Sylinko** および **Everywhere** の公式ブランド資産は **Sylinko Inc.** が権利を保有し、マスコット **Evy（エブリ）**（`img/Evy/**`）の権利は **The Everywhere Authors** / 該当権利者が保有します（`All Rights Reserved`、非商用ファンアートは歓迎）。詳細は [TRADEMARK.md](TRADEMARK.md) を参照してください。
- サードパーティコンポーネントの通知は [ThirdPartyNotices.txt](ThirdPartyNotices.txt) に記載しています。

## Star History

<a href="https://www.star-history.com/?type=date&repos=Sylinko%2FEverywhere">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&theme=dark&legend=top-left" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=Sylinko/Everywhere&type=date&legend=top-left" />
  </picture>
</a>

<p align="right"><a href="#readme-top">先頭に戻る ↑</a></p>

<!-- MARKDOWN LINKS & IMAGES -->

[.NET 11]: https://img.shields.io/badge/.NET_11-512BD4?style=for-the-badge&logo=dotnet&logoColor=white
[.NET-url]: https://dotnet.microsoft.com/
[Avalonia]: https://img.shields.io/badge/Avalonia-1c2e5f?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB3aWR0aD0iODYiIGhlaWdodD0iODYiIHZpZXdCb3g9IjAgMCA4NiA4NiIgZmlsbD0ibm9uZSIgeG1sbnM9Imh0dHA6Ly93d3cudzMub3JnLzIwMDAvc3ZnIj4KPGcgY2xpcC1wYXRoPSJ1cmwoI2NsaXAwXzU5OV8xMTA3KSI+CjxwYXRoIGQ9Ik03NC44NTM1IDg1LjgyMzFDNzUuMDI2MyA4NS44MjMxIDc1LjE5NTQgODUuODIzMSA3NS4zNjc5IDg1LjgyMzFDODAuNzM0NyA4NS44MjMxIDg1LjE0MzkgODEuODAyNyA4NS43NjE0IDc2LjYwMTlMODUuODM1NyA0MS43NjA0Qzg1LjIyNTUgMTguNTkzMSA2Ni4yNTM3IDAgNDIuOTM5MyAwQzE5LjIzOTkgMCAwLjAyNzcxIDE5LjIxMjIgMC4wMjc3MSA0Mi45MTE2QzAuMDI3NzEgNjYuMzU3MyAxOC44MzA5IDg1LjQxOCA0Mi4xOCA4NS44MjMxSDc0Ljg1MzVaIiBmaWxsPSIjRjlGOUZCIi8+CjxwYXRoIGZpbGwtcnVsZT0iZXZlbm9kZCIgY2xpcC1ydWxlPSJldmVub2RkIiBkPSJNNDMuMDU4NSAxNC42MTQzQzI5LjU1MTMgMTQuNjE0MyAxOC4yNTU1IDI0LjA4MiAxNS40NDU0IDM2Ljc0MzJDMTguMTM1NyAzNy40OTc1IDIwLjEwODcgMzkuOTY3OSAyMC4xMDg3IDQyLjg5OTJDMjAuMTA4NyA0NS44MzA1IDE4LjEzNTcgNDguMzAxIDE1LjQ0NTQgNDkuMDU1MkMxOC4yNTU1IDYxLjcxNjQgMjkuNTUxMyA3MS4xODQyIDQzLjA1ODUgNzEuMTg0MkM0Ny45NzU0IDcxLjE4NDIgNTIuNTk5MyA2OS45Mjk2IDU2LjYyNzYgNjcuNzIzVjcwLjk5MjZINzEuMzQzNVY0NC4wNzE2QzcxLjM1NjkgNDMuNzEzOCA3MS4zNDM1IDQzLjI2MDMgNzEuMzQzNSA0Mi44OTkyQzcxLjM0MzUgMjcuMjc3OSA1OC42Nzk5IDE0LjYxNDMgNDMuMDU4NSAxNC42MTQzWk0yOS41MDk2IDQyLjg5OTJDMjkuNTA5NiAzNS40MTY0IDM1LjU3NTcgMjkuMzUwMyA0My4wNTg1IDI5LjM1MDNDNTAuNTQxNCAyOS4zNTAzIDU2LjYwNzQgMzUuNDE2NCA1Ni42MDc0IDQyLjg5OTJDNTYuNjA3NCA1MC4zODIxIDUwLjU0MTQgNTYuNDQ4MSA0My4wNTg1IDU2LjQ0ODFDMzUuNTc1NyA1Ni40NDgxIDI5LjUwOTYgNTAuMzgyMSAyOS41MDk2IDQyLjg5OTJaIiBmaWxsPSIjMTYxQzJEIi8+CjxwYXRoIGQ9Ik0xOC4xMDUgNDIuODgwNUMxOC4xMDUgNDUuMzgwMyAxNi4wNzg1IDQ3LjQwNjggMTMuNTc4NyA0Ny40MDY4QzExLjA3ODkgNDcuNDA2OCA5LjA1MjM3IDQ1LjM4MDMgOS4wNTIzNyA0Mi44ODA1QzkuMDUyMzcgNDAuMzgwNyAxMS4wNzg5IDM4LjM1NDIgMTMuNTc4NyAzOC4zNTQyQzE2LjA3ODUgMzguMzU0MiAxOC4xMDUgNDAuMzgwNyAxOC4xMDUgNDIuODgwNVoiIGZpbGw9IiMxNjFDMkQiLz4KPC9nPgo8ZGVmcz4KPGNsaXBQYXRoIGlkPSJjbGlwMF81OTlfMTEwNyI+CjxyZWN0IHdpZHRoPSI4NiIgaGVpZ2h0PSI4NiIgZmlsbD0id2hpdGUiLz4KPC9jbGlwUGF0aD4KPC9kZWZzPgo8L3N2Zz4K
[Avalonia-url]: https://avaloniaui.net/
