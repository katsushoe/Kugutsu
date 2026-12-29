# Kugutsu 文書一覧

 [English](DOCUMENTS.md) | 日本語

このページはKugutsuの公開文書への入口です。英語版は[DOCUMENTS.md](DOCUMENTS.md)です。

## はじめに

開発版の[Kugutsu Tab Linkの操作手順](docs/chrome-extension.md)、[プライバシーポリシー](docs/chrome-privacy.md)、[設計判断](docs/adr/0015-chrome-extension.md)を参照できます。

| 文書 | 読者 | 用途 |
| --- | --- | --- |
| [README.ja.md](README.ja.md) | 利用者・開発者 | 製品概要、インストール、最短起動手順 |
| [MCP_SETUP.ja.md](MCP_SETUP.ja.md) | 利用者 | MCPサーバの登録と接続確認 |
| [CONFIG.ja.md](CONFIG.ja.md) | 利用者・運用者 | 実行時設定の概要 |
| [COMMANDS.ja.md](COMMANDS.ja.md) | MCP利用者・開発者 | MCPツールと要求のライフサイクル |

## 製品リファレンス

| 文書 | 用途 |
| --- | --- |
| [SPECIFICATION.md](SPECIFICATION.md) | 製品、設定、プロトコル、操作の詳細仕様 |
| [docs/USAGE.md](docs/USAGE.md) | 依頼例、操作結果、問題の切り分け |
| [docs/ALOE_BATCH.md](docs/ALOE_BATCH.md) | Aloeバッチの構文と例 |
| [docs/UI_PROFILES.md](docs/UI_PROFILES.md) | UIプロファイル形式と画像操作の制約 |
| [docs/CRAYWORK_PROFILE.md](docs/CRAYWORK_PROFILE.md) | Craywork用UIプロファイル例 |
| [config/appsettings.json](config/appsettings.json) | 実行時設定のサンプル |

## 開発・配布

| 文書 | 用途 |
| --- | --- |
| [PACKAGES.md](PACKAGES.md) | 直接参照パッケージと更新時の確認事項 |
| [installer/README.md](installer/README.md) | インストーラーのビルド、前提条件、更新、削除 |
| [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) | 第三者コンポーネントとライセンス表記 |
| [docs/adr/](docs/adr/) | アーキテクチャ決定記録 |

## 文書の正本

操作と設定の詳細仕様は `SPECIFICATION.md` を正本とします。接続手順と利用者向けの操作例は `MCP_SETUP.ja.md` と `docs/USAGE.md` に記載し、仕様の全文は重複させず各正本へ誘導します。
