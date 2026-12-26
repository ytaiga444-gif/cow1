# cow1 設計書

- 版: 0.3（2026-12-26）
- 状態: Phase 1 まで実装・実機確認済み。アプリのバージョンは 0.60 (PoC)
- 名称: 現在の表記は `COW1 (Copilot Wrapper 1)`（exe 名は `cow1`）。正式名は初期リリース時に確定する（後述の「商標」を参照）

---

## 1. 目的と背景

コーディングエージェント（Claude Code、GitHub Copilot Agent など）は使えないが、ブラウザから
**Microsoft Copilot（エンタープライズデータ保護付き）** は使える、という環境で、
Copilot を「頭脳」として使い、**ファイルの作成・更新は手元のアプリが行う** 対話型の
コーディング支援ツールを作る。

```
 人 ──(仕様・指示)──▶ cow1 ──(ブラウザ操作)──▶ Copilot Web
 人 ◀─(提案・確認)─── cow1 ◀─(応答テキスト)── Copilot Web
                        │
                        └─(人が承認したものだけ)─▶ ローカルのファイル
```

### 1.1 方針

| 項目 | 方針 |
|---|---|
| 言語・基盤 | C# / .NET 10 / WinForms |
| 外部ライブラリ | 原則使わない。BCL（`ClientWebSocket`、`System.Text.Json` など）で作る |
| 対話 | 人との対話が中心。ファイルへの書き込みは必ず人の承認を経る |
| 配布 | AS-IS のフリーソフト。MIT License で GitHub 公開を予定 |

### 1.2 やらないこと（初期スコープ外）

- Copilot API（Graph など）の利用。あくまでブラウザ画面を操作する
- 人の承認なしでのファイル書き込みやコマンド実行
- Edge のサイドバーにある Copilot の操作（Web 版の Copilot をタブで開いて使う）
- 複数の AI サービスへの同時対応（設定ファイルで切り替えられる設計にはしておく）

---

## 2. 前提環境

| 項目 | 開発環境（確認済み） | 利用環境（想定） |
|---|---|---|
| OS | Windows 11 | Windows 10/11 |
| .NET | SDK 10.0.405 | 不要（自己完結型で配布する。§10） |
| Edge | 159 | 会社管理の Edge |
| WebView2 ランタイム | 159 | Windows 11 は標準搭載 |
| Edge ポリシー | なし | 不明。`RemoteDebuggingAllowed` が無効にされている可能性あり |

---

## 3. 全体構成

### 3.1 ソリューション構成

```
cow1/
├─ docs/                     設計書など
├─ src/
│  ├─ Cow.App/               WinForms アプリ（exe）。画面と、各部品の組み立て
│  ├─ Cow.Core/              エージェント処理・応答の解析・ファイル操作・設定（UI に依存しない）
│  ├─ Cow.Browser/           IBrowserDriver の定義と、CDP による実装（外部依存なし）
│  └─ Cow.Browser.WebView2/  WebView2 による実装（任意。§5.4）
├─ sites/                    サイト定義（セレクタなど）。JSON
├─ templates/                Copilot に送る指示文のテンプレート。Markdown
└─ tests/                    （§11 を参照）
```

依存の向きは `App → Core → Browser（抽象）← Browser.WebView2` とする。
`Cow.Core` と `Cow.Browser` は外部依存ゼロに保つ。

### 3.2 主な部品

| 部品 | 役割 |
|---|---|
| `IBrowserDriver` | ブラウザ操作の抽象。ページを開く、テキストを入力する、JS を評価する |
| `CdpBrowserDriver` | Edge を専用のユーザーデータフォルダで起動し、CDP で操作する |
| `WebView2BrowserDriver` | アプリ内に WebView2 を埋め込んで操作する |
| `CopilotSession` | サイト定義に従って、Copilot へのメッセージ送信・完了待ち・応答取得を行う |
| `SessionRecorder` | 会話とログを、作業フォルダの `.cow/sessions/` に残す（§9） |
| `PromptTemplate` | `templates/*.md` を読む。1 ファイルに名前・回答ルール・念押しを持つ（§6.1） |
| `PromptBuilder` | テンプレートとユーザーの指示、添付するファイルから送信テキストを作る |
| `AttachmentLoader` | 添付するファイルを送信の直前に読み込む。読めないファイルと理由をまとめて返す |
| `ResponseParser` | 応答から「ファイル提案」を取り出す（§6） |
| `ZipProposalReader` | 受け取った zip から「ファイル提案」を作り、本文の提案と合わせる（§6.2） |
| `DownloadFolder` | zip を受け取る一時フォルダ。使い終わると消す |
| `Workspace` | 作業フォルダの範囲内に限ったファイルの読み書き、バックアップ、差分 |
| `MainForm`（`Cow.App`） | メイン画面。接続 → 送信 → 解析 → 提案の確認 → 適用 / 元に戻す、という処理の流れもここで管理する（§7） |
| `CommandRunner` | ビルドなど、許可されたコマンドの実行（Phase 3） |

---

## 4. 画面（対話インターフェース）

```
┌───────────────────────────────────────────────────────────────┐
│ [作業フォルダ: C:\work\foo ▼] [サイト: m365 ▼] [新しい会話] [⚙] │
├──────────────┬────────────────────────────────────────────────┤
│ ファイルツリー │ 会話                                           │
│ ☐ src/       │  👤 ○○を作って                                   │
│  ☑ A.cs      │  🤖 （Copilot の応答・要約）                       │
│  ☐ B.cs      │  ┌ ファイル提案 ───────────────────────────┐ │
│              │  │ ☑ 新規  src/Foo.cs        [差分] [内容]    │ │
│ (☑ = 次の送信 │  │ ☑ 更新  src/A.cs  +12 -3  [差分] [内容]    │ │
│  に添付)      │  │        [適用] [やり直しを依頼] [破棄]      │ │
│              │  └──────────────────────────────────────────┘ │
│              ├────────────────────────────────────────────────┤
│              │ [入力欄（複数行）]                  [送信 Ctrl+Enter] │
├──────────────┴────────────────────────────────────────────────┤
│ 状態: 応答待ち… (12 秒)   [中断]                     ログ ▲      │
└───────────────────────────────────────────────────────────────┘
```

- **画面の大きさ**: Edge の Copilot と左右に並べて使えるように、初期の大きさは 960 × 700、位置は画面の左端とする
- **作業フォルダが未選択のとき**: ［作業フォルダ…］と［Help］だけを使えるようにし、先に選ぶよう案内する
- **会話**: 人の入力、Copilot の応答、ファイル提案をカードとして時系列に並べる
- **差分表示**: 簡単な行単位の差分（LCS）を自前で実装し、別ウィンドウで表示する。提案の一覧の右クリックか、［差分を表示］で開く
- **送信内容の確認**: 送るテキストの全体を見せ、その場で書き換えられるようにする。上限を超えているときも開き、削れば送信できる
- **ファイルツリー**: チェックしたファイルの内容を、次の送信に添付する（ツリーの上の案内アイコンにマウスを乗せると説明が出る）。
  ファイルの増減は、アプリの画面に戻ったときに自動で反映する。F5 と、フォルダや何もないところの右クリックでも更新できる。ファイルの右クリックでは、`viewer` のプログラム（既定はメモ帳）で開ける。
  フォルダの開閉、スクロール位置、チェックは保つ。チェックしたファイルがなくなったら添付から外し、会話欄に知らせる
- **回答ルールの選択**: `templates` にあるテンプレートから選ぶ。会話の途中で切り替えると、次の送信に新しいルールを付ける。
  最後に選んだものを覚え、次の起動時に選んでおく
- **画像**: アプリからの添付には対応しない。アプリが開いた Edge の入力欄に画像を貼り付け、送信せずにアプリから本文を送ると、一緒に送られる
  （2026-12-26 実機確認済み）。手順を入力欄の上に常に表示する
- **表示の拡大率**: 固定の寸法は、拡大率に合わせて広げる（100% と 150% で確認）
- **ブラウザ**: CDP 方式では別ウィンドウの Edge。WebView2 方式ではタブ、または分割表示。
  ログインや CAPTCHA の対応のため、**ブラウザは常に人が見て操作できるようにする**
- **ログ**: 送ったテキスト、受け取った応答、ブラウザ操作の結果を時系列で表示し、ファイルにも保存する

---

## 5. ブラウザ操作

### 5.1 抽象インターフェース

```csharp
public interface IBrowserDriver : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct);                        // 起動・接続
    Task NavigateAsync(string url, CancellationToken ct);
    Task<JsonElement> EvaluateAsync(string script, CancellationToken ct); // JS を評価して結果を JSON で返す
    Task InsertTextAsync(string text, CancellationToken ct);      // フォーカス中の要素にテキストを入れる
    Task PressKeyAsync(string key, CancellationToken ct);         // Enter など
    Task ClickAsync(string selector, CancellationToken ct);
    Task<DownloadedFile> DownloadAsync(string selector, string directory, TimeSpan startTimeout, TimeSpan timeout, CancellationToken ct); // クリックして受け取る
    Task BringToFrontAsync(CancellationToken ct);                 // ログインなどで人に見せる
}
```

`CopilotSession` は、このインターフェースとサイト定義（§5.5）だけを使う。
実装を差し替えても上位の処理は変わらない。

### 5.2 CDP 方式（既定。外部依存ゼロ）

- 次のように Edge を起動する（設定で変更できる）

  ```
  msedge.exe --remote-debugging-port=<port> --user-data-dir=<専用フォルダ> --no-first-run <url>
  ```

- 専用フォルダの既定は `%LOCALAPPDATA%\cow1\edge-profile`。最初の 1 回だけ人がログインする
- 起動時に `http://127.0.0.1:<port>/json/version` を確認する。応答があれば既存の Edge に接続し、なければ起動する
- 操作するタブは `Target.createTarget` で作り、その targetId を覚えておく。人のタブには触らない
- 使う CDP コマンド: `Runtime.evaluate`（`returnByValue` と `awaitPromise` を使う）、`Input.insertText`、
  `Input.dispatchKeyEvent`、`Page.navigate`、`Page.bringToFront`、`Target.*`
- テキスト入力には `Input.insertText` を使う。React などで作られた入力欄は、
  JS で `value` を書き換えても反映されないことが多いため、実際のキー入力に近い方法を使う
- 待ち受けポートは 127.0.0.1 だけ。使用中なら別のポートにする

**リスク**: Edge のポリシー `RemoteDebuggingAllowed=false` が配られた環境では使えない。そのときは §5.4 の方式に切り替える。

### 5.3 ログインと条件付きアクセス

- 起動したら、サイト定義の `loggedInCheck` で入力欄があるかを判定する。
  なければ「ブラウザでログインしてください」と表示してブラウザを前面に出し、ログインできるまで定期的に確認する
- 条件付きアクセス（デバイスの準拠状態のチェック）で弾かれる場合は、専用プロファイル側の Edge 自体に職場アカウントでサインインしてもらう。
  その手順をヘルプに書く
- パスワードなどの認証情報を、アプリが扱ったり保存したりすることは一切しない

### 5.4 WebView2 方式（任意）

**結論: 同梱すれば使える。** NuGet パッケージ `Microsoft.Web.WebView2` のアセンブリ
（`Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll`、`WebView2Loader.dll`）は
再配布が認められており、配布する zip に入れれば利用者側でのインストール作業は要らない。
ランタイムは Windows 11 に標準で入っている。

| 観点 | CDP 方式 | WebView2 方式 |
|---|---|---|
| 外部依存 | なし | Microsoft の NuGet パッケージを 1 つ（ライセンス表記を同梱する） |
| `RemoteDebuggingAllowed` ポリシー | 影響を受ける | 影響を受けない（`ExecuteScriptAsync`、`CallDevToolsProtocolMethodAsync` で直接操作できる） |
| ログイン | Edge の専用プロファイルで行う | WebView2 のデータフォルダで行う。`AllowSingleSignOnUsingOSPrimaryAccount` で Windows の職場アカウントによる SSO が効く可能性がある |
| 画面 | Edge が別ウィンドウで開く | アプリ内に表示できる |
| ブラウザ拡張・Edge の機能 | 使える | 使えない |

- 方針: **Phase 0 は CDP 方式で検証する。WebView2 方式は Phase 4 で別のプロジェクトとして追加する**
  （`Cow.Browser.WebView2`）。外部依存を持つのはこのプロジェクトだけにする
- 両方を実装したら、どちらを使うかを設定で選べるようにする（`browser.driver: "cdp" | "webview2"`）
- 未決事項: 利用環境では WebView2 方式を既定にしたほうがよいかもしれない（§12）

### 5.5 サイト定義ファイル（設定ファイル化）

Copilot の画面構成は予告なく変わる。そのため、画面に依存する部分はすべて
`sites/*.json` に出し、アプリを再ビルドしなくても直せるようにする。

```jsonc
// sites/m365-copilot.json（例。セレクタは Phase 0 で実際の画面を見て決める）
{
  "id": "m365-copilot",
  "displayName": "Microsoft 365 Copilot Chat",
  "startUrl": "https://m365.cloud.microsoft/chat",
  "selectors": {
    "input":         "[contenteditable='true'][role='textbox'], textarea",
    "sendButton":    "button[aria-label*='送信'], button[aria-label*='Send']",
    "stopButton":    "button[aria-label*='停止'], button[aria-label*='Stop']",
    "responseItem":  "[data-testid='message'][data-author='bot']",
    "codeBlock":     "pre code",
    "downloadLink":  "a[download$='.zip' i]",     // 応答の中の zip のリンク（任意。なければ自動受け取りをしない）
    "newChatButton": "button[aria-label*='新しいチャット'], button[aria-label*='New chat']"
  },
  "loggedInCheck": "input",          // selectors のキー。この要素があればログイン済みとみなす
  "completion": {
    "mode": "stopButtonGone+stable", // 停止ボタンが消え、かつ本文が変化しなくなったら完了
    "stableMillis": 2000,
    "timeoutSeconds": 300
  },
  "limits": { "maxPromptChars": 12000 },
  "submit": "enter"                  // "enter" | "click"
}
```

- 1 つの項目に複数のセレクタを書いたときは、先頭から順に試す（多言語の UI や画面の変更に対応するため）
- 応答の取得など複雑な処理は、`sites/<id>/*.js` に JS として置くこともできる（省略した場合は組み込みのスクリプトを使う）
- 「セレクタの診断」機能を設ける。各セレクタに一致した件数を表示し、どの部分が壊れたかを人が判断できるようにする
- 次の 2 つの調査機能は普段は隠してあり、Shift を押しながら［診断］を開くと表示される
  - 「画像添付の調査」: 人が画像を添付する間の部品の増減を記録する
  - 「zip 受け取りの調査」: 最後の応答のリンクを調べ、zip を実際に受け取れるかを試す（作業フォルダには書き込まない）

---

## 6. Copilot とのやり取りの取り決め

Copilot の Web 版にはシステムプロンプトを設定する機能がない。
そのため、**会話の最初に送る指示文**（回答ルール）で応答の形式を指定する。2 回目以降の送信には、短い念押しだけを付ける。

回答ルールは `templates/*.md` から選ぶ。1 ファイルが 1 つのテンプレートで、書式は次のとおり。

```markdown
<!-- name: 画面に出す名前 -->
会話の最初に送る回答ルール
<!-- reminder -->
2 回目以降の送信に付ける念押し
```

- `name` を省略するとファイル名、`reminder` を省略すると念押しなしになる。書式が壊れたものは警告して飛ばす
- 同梱（ファイル名の番号順に、選択欄へ並ぶ）:

| ファイル | 用途 |
|---|---|
| `01.session-start-zip.md` | 会話の最初に送る。zip 形式 |
| `02.session-start-codeblock.md` | 会話の最初に送る。コードブロック形式 |
| `03.change-zip.md` | 会話の途中で zip 形式に切り替える（簡略な指示） |
| `04.change-codeblock.md` | 会話の途中でコードブロック形式に切り替える（簡略な指示） |

- どれを選ぶかは利用者の判断に任せる。アプリは切り替えを制限せず、確認も出さない（2026-12-26 決定）

### 6.1 ファイル提案の形式

**コードブロック形式**

````markdown
FILE: src/Foo.cs
```csharp
// ファイル全体の内容
```

DELETE: src/Old.cs
````

- `FILE:` の行のすぐ後に続くコードブロックを、**ファイル全体**の内容とみなす。差分やパッチは受け付けない（LLM が書く差分は崩れやすいため）
- `DELETE:` で削除を提案できる。削除は適用画面で個別にチェックしたものだけ実行する
- それ以外の文章は説明として会話欄に表示する
- 表記ゆれを受け付ける（Phase 1 で実装）: 行頭の飾り（`**`、`#`、`-`、絵文字）、パスのバッククォート・引用符、
  全角コロン、`./` や `\`、末尾の注記「（新規）」「(new)」。`FILE:` がコードブロックの 1 行目のコメント
  （`// FILE: x` など）に入ってしまった場合も救済する。ファイル名のないコードブロックは警告して無視する

**zip 形式**

- 作成・変更したファイルだけを、作業フォルダからの相対パスのまま 1 つの zip にまとめ、リンクで渡してもらう。会話にコードが並ばない
- 削除は、コードブロック形式と同じく本文の `DELETE:` で提案してもらう

### 6.2 応答の取り出し方

Copilot の画面に表示される時点で、Markdown は HTML に変換されている。そのため、次の 2 つの方法を用意する。

1. **DOM から取り出す（既定）**: 応答の要素の中を順にたどり、`FILE:` のテキストと、その後の
   `pre code` の `textContent` を組にして JSON で返す。コードは `textContent` から取るので、元のテキストのまま取れる
2. **コピーボタンを使う（予備）**: 応答のコピーボタンを押し、クリップボードから元の Markdown を受け取る

どちらも、取り出した結果を `ResponseParser` に渡して検証する。パスが不正なもの、コードブロックがないもの、
同じパスが重複しているものは警告として表示する。

**zip の受け取り**（選んだテンプレートに関係なく、応答に zip のリンクがあれば行う）

1. 最後の応答から `downloadLink` に一致するリンクを探す。複数あれば最後のものを使い、その旨を知らせる
2. CDP の `Browser.setDownloadBehavior` で保存先を一時フォルダ（`%LOCALAPPDATA%\cow1\downloads\`）に変え、リンクをクリックして受け取る。
   この設定は Edge 全体に効き、人が行うダウンロードにも影響するため、終わったら（失敗・中断でも）必ず元に戻す
3. zip はディスクに展開せずに読み、本文の提案（`DELETE:` など）と合わせて一覧に出す。同じファイルが両方にあれば zip を優先する
4. 受け取れなければ理由を表示する。［最後の応答を再解析］で再試行するか、人がダウンロードした zip を［zip ファイルから提案を読み込む…］で選ぶ

zip 全体が余分なフォルダ 1 つに包まれていそうな場合は、自動では直さず、警告を出してチェックを外す（本当に必要なフォルダかを判断できないため）。
対象は、zip や作業フォルダと同じ名前のもの、または外すと既存のファイル・フォルダに合うもの。

### 6.3 文字数制限への対応

- 上限は `settings.json` の `maxPromptChars` で変更できる。指定がなければサイト定義の `limits.maxPromptChars` を使う。
  アプリの上限を上げても、Copilot 側の上限は変わらない
- 上限を超える場合は、送信せずに知らせる（現状）
- 【見送り】超えた分を分割して送る機能は作らない（2026-12-26）。まず `maxPromptChars` を上げ、それでも足りない場合に再検討する
- 文字数を入力欄の近くに表示し、送る前に人が調整できるようにする。添付の中身は送信の直前まで読まないため、
  添付があるときはファイルサイズからの概算（「約」付き。日本語が多いと大きめに出る）を表示する。上限の判定は、送信時に実際の文字数で行う

### 6.4 会話の流れの例

1. 新しい会話を開始し、回答ルールを選ぶ（最初の依頼に付けて送る）
2. 人が仕様を入力し、必要なファイルにチェックを付ける → `PromptBuilder` が送信テキストを作って送る
3. 応答を取得（zip のリンクがあれば受け取る） → ファイル提案カードを表示 → 人が差分を確認し、適用・やり直し・破棄のどれかを選ぶ
4. （Phase 3）ビルドを実行 → エラーがあれば「このエラーを直して」とエラー内容を付けて送るかを人に確認する

---

## 7. 処理の流れと状態

流れの管理は `MainForm` が行う。状態遷移専用のクラスや、全体の状態を表す enum は設けていない。

```
待機中 ─送信─▶ 接続・準備の確認 ─▶ 送信中 ─▶ 応答待ち ─▶ 受信中 ─▶ 解析 ─▶ 待機中
                 （入力欄がなければ、                                （提案があれば一覧を表示）
                   ログインを待つ）

提案一覧（差分を確認） ─適用─▶ 書き込み（［元に戻す］で取り消せる）
                       └破棄─▶ 一覧を閉じる
```

| 段階 | 担当 |
|---|---|
| 接続・準備の確認、ログイン待ち | `MainForm.EnsureConnectedAsync` → `CopilotSession.WaitUntilReadyAsync` |
| 送信中・応答待ち・受信中 | `CopilotSession.SendAsync`。進み具合は `ChatPhase`（`Sending` / `WaitingFirstToken` / `Streaming` / `Done`）で通知する |
| 解析と一覧の表示 | `ResponseParser.Parse` → `MainForm.HandleProposals` → `Workspace.Plan` |
| 適用・元に戻す | `MainForm.ApplyChecked` / `UndoLast` → `Workspace.Apply` / `Undo` |

- ブラウザを使う処理（接続、送信、新しい会話、診断など）は `MainForm.RunAsync` を通し、同時に 1 つだけ実行する。
  実行中かどうかは `CancellationTokenSource`（`_cts`）の有無で判定する
- `RunAsync` で実行中の処理は［中断］で止められる（`CancellationToken`）。中断とエラーの表示も `RunAsync` にまとめ、終わったら次の操作を受け付ける
- ブラウザを使う処理は `async` で行って UI スレッドを止めず、進み具合は `IProgress<T>` で UI に伝える。
  適用と元に戻す処理は UI スレッドで同期的に行うため、中断の対象にならない
- 応答の開始がタイムアウトした場合はエラーにする。受信の途中でタイムアウトした場合は、そこまでの内容を応答として扱う
- 作業フォルダを選ぶまでは送信できないので、提案を受け取るときには必ず作業フォルダがある

---

## 8. ファイル操作と安全策

| 項目 | 内容 |
|---|---|
| 書き込める範囲 | 作業フォルダの中だけ。パスを正規化したうえで、作業フォルダの外を指していないかを確認する（絶対パス、`..`、別ドライブ、UNC パス、代替データストリーム `:` は拒否） |
| 承認 | すべての書き込みと削除は、人が適用画面で承認してから行う |
| バックアップ | 上書きや削除の前に `<作業フォルダ>/.cow/backup/<日時>/` へ元のファイルをコピーする。「直前の適用を元に戻す」機能を付ける |
| 適用の確認 | ［適用］を押すと、書き込むファイルの一覧を出して確認する。「確認メッセージを省略」を ON にすると、この確認だけを省く（既定は OFF。`<作業フォルダ>/.cow/state.json` に覚え、読めないときは OFF にする） |
| 除外 | `.git/`、`bin/`、`obj/`、`.cow/` のほか、設定で指定したパターンは、書き込みも添付もしない |
| 文字コード・改行 | 既存のファイルは元の文字コード（BOM の有無）と改行コードを保つ。新規ファイルは設定に従う（既定は UTF-8（BOM なし）、CRLF） |
| コマンド実行（Phase 3） | 設定の許可リストにあるコマンドだけ実行する（例: `dotnet build`）。実行するたびに人の確認を取る |
| 機密情報 | 添付するファイルは人が選ぶ。送信前の確認画面で、送るテキスト全体を見られるようにする（確認画面に出した内容、または書き換えた内容をそのまま送る） |
| 添付の読み込み | 送信の直前に読み込む。1 件でも読めなければ送信を中止し、ファイル名と理由を表示する（読めないファイルのチェックをまとめて外せる） |
| zip の受け取り | 書き込みは人が［適用］を押すまで行わない。パスは他の提案と同じ検査をする。500 件または展開後 20 MB を超える zip は読まない。`maxFileBytes` を超えるファイルとバイナリは対象外にして警告する。一時フォルダの zip は読んだ後に消す |
| デバッグポート | CDP のポートは 127.0.0.1 でしか待ち受けないが、同じ PC の他のプロセスからは接続できる（＝ログイン済みの専用 Edge を操作できる）。README に明記し、使わないときは専用 Edge を閉じるよう案内する。WebView2 方式にはこの問題がない |

---

## 9. 設定

アプリは「ポータブル」として配布する前提で、設定ファイルは exe と同じフォルダに置く。
ユーザー個別の設定（最後に使った作業フォルダなど）は `%LOCALAPPDATA%\cow1\` に保存する。

```jsonc
// settings.json
{
  "browser": {
    "driver": "cdp",                               // "cdp" | "webview2"
    "edgePath": "",                                // 空なら自動で探す
    "userDataDir": "%LOCALAPPDATA%\\cow1\\edge-profile",
    "debugPort": 9333
  },
  "site": "m365-copilot",                          // sites/<id>.json
  "maxPromptChars": null,                          // 1 回に送る文字数の上限。null ならサイト定義の値。0 以下は警告してサイト定義の値を使う
  "workspace": {
    "exclude": [".git/", "bin/", "obj/", ".cow/", "*.exe", "*.dll"],
    "newFileEncoding": "utf-8",
    "newFileLineEnding": "crlf",
    "maxFileBytes": 1048576,                       // これより大きいファイルは添付も更新もしない（バイト）
    "maxTreeFiles": 5000                           // ファイルツリーに表示するファイル数の上限
  },
  "viewer": "notepad.exe",                         // ファイルツリーの右クリックメニューで、ファイルを開くプログラム
  "commands": {                                    // Phase 3
    "allowed": ["dotnet build", "dotnet test"]
  },
  "log": { "dir": "%LOCALAPPDATA%\\cow1\\logs", "keepDays": 14 }
}
```

- 読み書きには `System.Text.Json` を使う。コメントと末尾のカンマを許容する設定にする
- 会話とログは `<作業フォルダ>/.cow/sessions/<日時>/` の `chat.md` と `log.txt` に、1 件ごとに追記して残す（`SessionRecorder`）。
  起動、作業フォルダの切り替え、［新しい会話］のたびに新しいフォルダにする。残すのは会話欄に出た内容で、添付したファイルの中身は残さない。自動では消さない

---

## 10. 配布

- 形式: zip（インストーラーなし）。展開すればすぐ使える
- ビルド: `publish.ps1` が `dist/` に次の 2 種類の zip を作る（バージョンは `Cow.App.csproj` の `<Version>`）
  - `cow1-<版>-win-x64-standalone.zip`: **自己完結型**。.NET ランタイムがない PC でも動く（約 42 MB）
  - `cow1-<版>-win-x64-dotnet10.zip`: .NET 10 Desktop Runtime がインストール済みの PC 用（約 0.2 MB）
- exe は**単一ファイル**（`PublishSingleFile`）。設定ファイル類は exe の隣に置き、再ビルドなしで編集できる。
  WebView2 を同梱する場合（Phase 4）は、ネイティブ DLL との相性を確認して見直す
- 同梱するもの（現状）: `cow1.exe`、`settings.json`、`sites/m365-copilot.json`、`templates/`、`LICENSE.txt`（MIT）。
  模擬ページ（`sites/mock*`）は開発用なので含めない
- 今後追加するもの: 利用者向けの `README`、`THIRD-PARTY-NOTICES.txt`（WebView2 を同梱する場合のみ）
- バージョン情報画面（Help → About COW1...）: 名称、バージョン、作者（ytaiga444-gif）、
  「Built with Claude Code (Anthropic)」、著作権表記、MIT License、Microsoft とは無関係である旨を英語で表示し、
  `LICENSE.txt` をメモ帳で開ける
- 免責: MIT License の「AS IS」条項に加え、README に次のことを明記する
  - 利用する前に、所属組織の利用規程（AI の利用規程、ブラウザの自動操作の可否）を確認すること
  - Microsoft とは無関係の非公式ツールであること

### 10.1 商標

`Copilot` は Microsoft の商標。当初は製品名に使わない方針だったが、2026-12-19 に
`COW1 (Copilot Wrapper 1)` という表記を使うことにした。その代わり、バージョン情報画面と README に次の注記を入れる。

> Not affiliated with or endorsed by Microsoft. "Copilot" is a trademark of Microsoft Corporation.

説明文で「Microsoft Copilot の Web 版で動作する」と書くのは問題ない。

---

## 11. テスト

- `Cow.Core` の `ResponseParser`、パスの検証、差分、プロンプトの組み立ては、ブラウザを使わないユニットテストの対象にする
- テストの仕組み: 開発時だけ MSTest（Microsoft 製）を使う。配布物には含まれない。
  外部依存を完全にゼロにしたい場合は、小さな自前のテストランナー（コンソールアプリ）でもよい → §12
- ブラウザまわり: 模擬ページ（`sites/mock/mock-chat.html`）をヘッドレスの Edge で開き、CDP 経由で
  送信・応答の取得・コードブロックの取り出しを確認する（実際の Copilot には接続しない）。
  模擬ページはクエリで、入力欄の作り直し・Enter 無効・Copilot 風のコードエディタなどを再現できる
- 現状: MSTest で 106 件（2026-12-26 時点、すべて合格）

---

## 12. 未決事項

| # | 内容 | 決める時期 | 状況 |
|---|---|---|---|
| 1 | 正式な製品名 | 初期リリース時 | 仮に `COW1 (Copilot Wrapper 1)` を使用中（§10.1） |
| 2 | 利用環境での既定のブラウザ操作方式（CDP / WebView2） | Phase 4 の後 | 未決 |
| 3 | テストの仕組み（MSTest / 自前） | Phase 1 の開始時 | ✔ MSTest に決定 |
| 4 | 対象サイトのセレクタと完了判定 | Phase 0 | ✔ `sites/m365-copilot.json` に決定（実機確認済み） |
| 5 | Copilot に一度に送れる文字数の実測値 | Phase 0 | 未実測（実測は見送り）。初期値は 12000 で、`settings.json` で変更できる |
| 6 | 単一ファイル化するかどうか | Phase 4 | ✔ CDP 版は単一ファイルにした。WebView2 版は Phase 4 で再確認 |

---

## 13. 開発の段階

| Phase | 内容 | 完了条件 |
|---|---|---|
| 0 ✔ | 試作: CDP クライアント、Edge の起動と接続、Copilot へのテキスト送信、応答の取得 | 最小限の画面から「こんにちは」を送り、応答の本文を取得して表示できる（2026-12-18 実機確認済み） |
| 1 ✔ | ファイル提案の取り決め、`ResponseParser`、`Workspace`、適用画面（差分・バックアップ） | 仕様を送ると、複数のファイルが作られ、元に戻すこともできる（実機確認済み。Copilot のコードエディタ形式のコードブロックにも対応） |
| 2 △ | 対話の画面を仕上げる（ファイルツリー、添付、会話の履歴、設定画面、セレクタの診断） | 日常的に使える（済: ファイルツリー（自動更新）、添付（送信の直前に読み込み）、文字数の上限の設定、回答ルールの選択、zip の自動受け取り、右クリックでメモ帳表示、会話とログの保存、送信内容の書き換え、セレクタの診断・画面調査。未: 過去の会話をアプリで読み返す画面、設定画面、ファイル提案の［やり直しを依頼］。見送り: 長いプロンプトの分割） |
| 3 | 許可したコマンドの実行と、エラーを Copilot に返す流れ | 「ビルドが失敗したら直してもらう」を 1 ボタンで回せる |
| 4 | WebView2 方式（任意） | 設定で方式を切り替えられる |
| 5 △ | 配布の準備（README、ライセンス、zip の作成） | 初期リリース（済: `LICENSE.txt`（MIT）、バージョン情報画面、`publish.ps1` による 2 種類の zip。未: 利用者向け README、GitHub での公開） |

✔ = 完了、△ = 一部完了（2026-12-26 時点）
