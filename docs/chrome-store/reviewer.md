# Kugutsu Tab Link 0.1.0 | Review instructions

## Setup

Use a Windows desktop with Chrome 106 or later, a clean non-incognito profile, and the submitted extension. Install the matching Kugutsu MSI for this extension ID. Start Kugutsu under the same Windows account and verify the tray icon. No website account or personal data is required for the test page.

In a desktop MCP client, add a local stdio server named `kugutsu`. Use the installed `bin\Kugutsu.McpProxy.exe` as the command with no arguments. Reconnect the client. Call `get_version` and check that it returns the version of the supplied build. Use the same connection throughout. A client that can call MCP tools directly does not need an AI service.

Open the supplied HTTPS test page ending in `review.html`. Keep a second ordinary tab open. Do not reload the test page during the test.

## How to run each operation

Call `execute_operation` with a new UUID as `requestId` and one operation object below as `operation`. Poll `get_request` with that requestId until the state is no longer queued or running. Inspect `data.operations[0].data` or `error.code`. Replace TAB with the full tabId from the latest list. Do not reuse a requestId for another operation.

## Read-only access

1. On the test page, open Kugutsu Tab Link. Leave the checkbox clear and click 「このページの読み取りを許可」. Check that 「読み取りを許可中」 appears. Switch to the second tab.
2. Run `{"name":"chrome.list","args":{}}`. Find the tab matching the test origin and the short ID in the popup. Expect write to be false.
3. Run `{"name":"chrome.read","args":{"tabId":"TAB","selector":"#title"}}`. Expect 「タブ操作テスト」.
4. Run `{"name":"chrome.fill","args":{"tabId":"TAB","selector":"#message","text":"test"}}`. Expect ACCESS_DENIED.

## Background editing and revocation

1. On the test page, open the extension again. Check 「入力・クリックも許可する」 and click 「読み取り・入力・クリックを許可」. Wait for 「入力・クリックを許可中」. Switch to the second tab.
2. Repeat chrome.list. Use the **new** tabId with write set to true.
3. Run `{"name":"chrome.read","args":{"tabId":"TAB","selector":"#result"}}`. Expect 「操作待ち」.
4. Run `{"name":"chrome.fill","args":{"tabId":"TAB","selector":"#message","text":"確認できました"}}` followed by `{"name":"chrome.click","args":{"tabId":"TAB","selector":"#apply"}}`.
5. Read #result again. Expect 「反映済み　確認できました」. The second tab should still be active. The test page only updates local text.
6. Return to the test page, open the extension and click 「このページの許可を解除」. Expect 「未許可」. With no other grants, chrome.list returns BROWSER_CONNECTION_LOST. With other grants the removed tab disappears from the list.

If the popup reports a connection error, confirm that the matching MSI is installed and Kugutsu is running, then grant access again. Use only the test page and sample text.
