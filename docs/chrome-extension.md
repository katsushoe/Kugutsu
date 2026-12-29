# Kugutsu Tab Link

Chromeで開いているページを利用者が指定し、Windows版Kugutsuからバックグラウンドで操作するための拡張です。開発版です。公開済みのKugutsu 1.0.3.16には接続機能がありません。

## 利用手順

1. 対応するKugutsuのMSIをWindowsに導入し、本体を起動します。Chromeで同じ配布元の拡張を導入します。
2. 対象のHTTPまたはHTTPSページで「Kugutsu Tab Link」を開き、表示されたオリジンを確認します。読み取りのみの場合は「このページの読み取りを許可」を押します。入力が必要な場合に限り「入力・クリックも許可する」を選び、許可ボタンを押します。
3. 「読み取りを許可中」または「入力・クリックを許可中」と表示されたら、別のタブに切り替えられます。許可したタブには R または RW の印が出ます。同じサイトを複数開く場合は表示されたIDの先頭8文字をAIに伝え、一覧のtabIdと照合します。
4. 操作が終わったら「このページの許可を解除」または「すべて解除」を押します。接続が切れた場合はKugutsuを起動して再度許可します。更新の前にもすべての許可を解除してください。

許可したページの本文は接続先のAIに渡せます。操作権限のあるクライアントは共有中のすべてのページにアクセスできます。機密情報を含むページや信頼できないページは許可しないでください。入力とクリックはページ内の送信・購入などを引き起こす可能性があります。送信前に内容を利用者が確認してください。

## 操作

MCPの `execute_operation` で次の操作を指定し、`get_request` で結果を取得します。下の例は読み取りです。

~~~json
{"name":"chrome.read","args":{"tabId":"11111111-1111-4111-8111-111111111111","selector":"main"}}
~~~

| 操作 | args | 結果 |
| --- | --- | --- |
| chrome.list | 空オブジェクト | 許可済みページの tabs。各要素は tabId、origin、write |
| chrome.read | tabId、selector | 表示テキスト text、先頭8192文字まで |
| chrome.fill | tabId、selector、text | テキスト系入力欄またはtextareaに最大4096文字を入力し、filledを返す |
| chrome.click | tabId、selector | 要素のclickを呼び、clickSentを返す。遷移や送信の完了を保証しない |

tabIdは許可時に発行するUUIDです。WebDriverのIDとは別です。selectorはメイン文書内で1件に一致するCSSセレクター（最大512文字）です。フレーム、パスワード・ファイル入力欄、シークレットウィンドウ、ブラウザーの設定画面は対象外です。最大16ページ、1プロファイルに対応します。操作は順番に実行します。読み取りと入力は画面上のフォーカスを変更しませんが、サイト自身のイベント処理でウィンドウが開く場合があります。

ページの変更や再読み込みで許可が失効します。ユーザー操作が必須の機能、凍結ページには制約があります。接続前や最後の許可を解除した後は BROWSER_CONNECTION_LOST、失効IDは BROWSER_TAB_NOT_FOUND、権限不足は ACCESS_DENIED、要素の不一致は DOM_ELEMENT_NOT_FOUND または DOM_ELEMENT_AMBIGUOUS です。応答待ちは最大10秒。タイムアウト時は結果を確認し、二重送信を避けてください。

## 複数のAIで利用する場合

開発版1.0.5.0以降では、許可IDごとに最後の操作成功から60秒間、操作した論理セッションが専有します。別のAIは別タブを使用できます。同じセッションを共有すると区別できません。[専有の更新と解放](USAGE.md#51-aiごとにタブを分けて使う開発版1050以降)を参照してください。

## 配布担当者向け

1. リポジトリ直下でPowerShell 7とNode.jsを使い `./scripts/Pack-ChromeExtension.ps1` を実行します。ZIPは `artifacts/chrome/` に生成されます。
2. 承認を得て[デベロッパーダッシュボード](https://chrome.google.com/webstore/devconsole/)の新規アイテムにZIPを下書きとしてアップロードします。既存アイテムがある場合は同じものを更新します。
3. ダッシュボードの拡張ID（a〜pの32文字）を使い、Releaseビルド後に `dotnet build installer/Kugutsu.wixproj -p:ChromeExtensionId=$id` でMSIを作成します。ID省略時はChromeへの登録を行いません。生成されるNative MessagingマニフェストはこのIDだけを許可します。実際のIDで接続と更新・削除を確認します。
4. 説明、アイコン、スクリーンショット、プライバシーポリシーの公開URL、権限理由、審査用の操作手順を登録します。配布範囲は Unlisted を選び、承認後に審査へ提出します。公開後はURLを知る人が導入できます。
5. 安定性を確認後に承認を取り、同一アイテムの Visibility を Public に変更して再公開します。

設計は[ADR 0015](adr/0015-chrome-extension.md)、配布設定は[Google公式資料](https://developer.chrome.com/docs/webstore/cws-dashboard-distribution)を参照してください。
