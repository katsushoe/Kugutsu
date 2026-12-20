# PowerShellへの入力をコンソール入力バッファへ書き込む

- Status: 採用（2026-12-19、開発機で補助プロセス単体とMCP経由の操作を実機確認）

## Context

`powershell.send_keys`は専用コンソールを前面化し、入力の直前ごとに前面ウィンドウとフォーカスを確認してからSendInputで文字・キーを送っていました。2026-12-19に開発機で、PowerShellが前面化した1～4秒後に利用者のウィンドウ（Chrome、Claudeデスクトップアプリ）が毎回前面へ戻り、8回中8回FOCUS_FAILEDになりました。利用者が操作しないWindows Sandboxでは8回中8回成功しています。前面の確認は誤入力を防いでいましたが、利用者が作業している間は入力できませんでした。前面が戻る仕組みは特定できておらず、他のアプリが前面を取り戻すことはKugutsuからは止められません。

## Decision

`powershell.send_keys`は前面化・フォーカス確認・SendInputを使わず、対象コンソールの入力バッファへ直接書き込みます。Windows Terminal（`terminal.send_keys`）と一般アプリの入力は変更しません。

ADR 0003の補助プロセス`Kugutsu.ConsoleProbe.exe`に入力モード（第1引数`--input`）を追加します。MCP本体はこれまでどおりAttachConsoleを呼びません。

1. 補助プロセスはPID・開始FILETIME・期待HWNDを受け、対象の開始時刻を確認してAttachConsoleし、GetConsoleWindowと接続中プロセス一覧を照合して、所属メタデータを標準出力の1行目として返します。
2. 本体は所属メタデータを検証し、シェル以外の接続中プロセスがシェルの子孫であることをプロセス木で照合し、Console Hostとの関係とセッションの管理参照の世代を再照合します。補助プロセスが接続中のため、ここで別の所属確認プロセスは起動しません。
3. 照合が通った後にだけ、本体は入力内容（文字列とキー列）をUTF-8 JSONとして補助プロセスの標準入力へ渡します。入力内容をコマンドラインには置きません。照合に失敗した場合は入力を渡さずに補助プロセスを終了します。
4. 補助プロセスは書込み直前に接続中プロセスが照合時から変わっていないことを再確認し、`CONIN$`へWriteConsoleInputWで書き込み、送った件数を返します。
5. 文字はUTF-16単位ごとに押下・解放の組で書きます。現在のキーボード配列で対応するキーがあれば仮想キーとShiftを付け、Ctrl・Altを要する文字は文字だけで書きます。キーは修飾キーを押下状態として付けます。
6. 修飾がCtrlだけのCは、その時点のコンソールが処理済み入力（ENABLE_PROCESSED_INPUT）なら、キーボードの場合のConsole Hostと同じくCtrl+Cシグナル（GenerateConsoleCtrlEvent、補助プロセス自身は無視）として送り、そうでなければキーとして書きます。入力バッファにCtrl+Cのキーを書いても実行中のコマンドは中断しないためです（2026-12-19に実測）。

入力を渡すまでの失敗はSESSION_TARGET_UNRESOLVED、渡した後の失敗と40秒の期限超過はINPUT_SEND_FAILEDです。入力を渡した後は、途中まで書かれた状態を避けるため、要求の取消でも補助プロセスを中断せず完了を待ちます。コンソール入力にはWinキーの状態がないため、Win修飾はINVALID_ARGUMENTとします。

## 代替案と不採用理由

- 前面化に失敗したら前面化をやり直す: 利用者のウィンドウと前面を奪い合い、作業を妨げます。
- 前面が戻る原因の調査を先に行う: 原因が分かっても、他のアプリが前面を取り戻すことは防げません。
- MCP本体でのAttachConsole: ADR 0003と同じ理由で、本体のプロセス全体の状態・終了へ影響します。
- 入力内容をコマンドライン引数で渡す: 他のプロセスから参照できるため、入力内容を保存しない方針に反します。

## 影響範囲

`powershell.send_keys`、`ConsoleShellBinding`、`ConsoleAssociationProbe`、`ShellSessionRegistry`（所属確認を省いた参照照合）、`Kugutsu.ConsoleProbe`、監査ログの失敗段階`InputWrite`へ適用します。結果の形式（inputSent、sentTextUnits、sentKeys、commandCompletion:not_observed）は変えません。FOCUS_FAILEDとINPUT_STATE_UNSAFEは`powershell.send_keys`では発生しなくなります。

## セキュリティ条件

入力先の確定はADR 0003の所属確認と同じ照合に依存し、照合と書込みはOS上で原子的ではありません。書込み直前の再確認で、照合後に別のプロセスがコンソールへ接続した場合は書き込みません。入力内容はログ・コマンドライン・返却値に含めません。入力内容は通常のシェル権限で実行されます。

## 運用条件

利用者が別のウィンドウで作業している間も入力でき、前面ウィンドウは変わりません。コンソールのウィンドウは前面化されないため、利用者が入力の様子を見るにはそのウィンドウを自分で表示します。Ctrl+C無視の属性を持って起動されたシェルには、Ctrl+Cシグナルが届きません（Kugutsuの`powershell.launch`で起動したシェルは該当しない想定ですが、実機では未確認です）。

## 実装・検証・文書への対応

上記の各クラスと補助プロセスを実装し、全体ビルドで警告0件・エラー0件を確認しました。2026-12-19に開発機で補助プロセスを直接起動し、Explorer経由で起動したconhost上のWindows PowerShell 5.1へメモ帳を前面にしたまま書き込み、英字と日本語のコマンド実行、入力途中の行のCtrl+Cによる取消、実行中コマンドのCtrl+Cによる中断を確認しました。同日、開発版の本体と中継プロセスを使い、MCP経由で`powershell.launch`→`powershell.send_keys`（6回）→`powershell.exit`を、利用者のChromeが前面にある状態で行い、コマンド実行・日本語・Ctrl+Cによる中断・Win修飾の拒否を確認しました。前面ウィンドウは変わりませんでした。2026-12-20、公開版1.0.3.10のインストール版でMCP経由の確認を3回行い、いずれもコマンド実行・日本語・Ctrl+Cによる中断・Win修飾の拒否は仕様どおりでした。ただし1回だけ最初のコマンドが実行されず（send_keysは成功を返し、補助プロセスは全件の書込みを報告）、その後の4回の確認では再現せず、原因は未特定です。追加調査で、Windows PowerShell 5.1のコンソールホストが入力バッファを消すのはCtrl+Breakと`FlushInputBuffer`の明示呼出しだけで、PSReadLine 2.0.0やプロファイルによる消去もないことを確認しました。後に送った入力が実行されていたため、起動の遅れではなく最初の入力の消失と推定しますが、CPU負荷下での追加11回でも消失と断定できる再現はなく、原因は特定できていません。pwsh 7と高負荷時は未確認です。仕様書P10-10と操作表へ反映しました。

参照: [WriteConsoleInput](https://learn.microsoft.com/en-us/windows/console/writeconsoleinput)、[GenerateConsoleCtrlEvent](https://learn.microsoft.com/en-us/windows/console/generateconsolectrlevent)、[SetConsoleCtrlHandler](https://learn.microsoft.com/en-us/windows/console/setconsolectrlhandler)、[GetConsoleMode](https://learn.microsoft.com/en-us/windows/console/getconsolemode)。
