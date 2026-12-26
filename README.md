# cow1（作業名・試作中）

Microsoft Copilot の Web 版をブラウザ操作で使い、ファイルの作成は手元のアプリで行う対話型のコーディング支援ツール（Windows / .NET 10 / WinForms）。
設計は [docs/design.md](docs/design.md) を参照。

> Microsoft とは無関係の非公式ツールです。利用する前に、所属組織の利用規程を確認してください。

## 現在の状態: Phase 1（試作）

- Edge を専用プロファイルで起動し、CDP で接続する（Phase 0）
- Copilot へのテキスト送信、応答の完了待ち、本文とコードブロックの取得（Phase 0）
- 作業フォルダのファイルを選んで添付し、回答ルール（`templates/*.md`）付きで依頼する（Phase 1）
- 応答の `FILE:` / `DELETE:` からファイル提案を作り、差分を確認して適用、［元に戻す］で取り消す（Phase 1）
- セレクタ診断・画面調査（`sites/*.json` のセレクタを実際の画面に合わせるための機能）

## ビルドと実行

```powershell
dotnet build cow1.slnx
dotnet test cow1.slnx          # 模擬ページ + ヘッドレス Edge の結合テストを含む
src\Cow.App\bin\Debug\net10.0-windows\cow1.exe
```

## 使い方（試作版）

1. 「サイト」で **模擬チャット（動作確認用）** を選んで［接続］し、何か送信して動作を確認する
2. 「サイト」で **Microsoft 365 Copilot Chat** を選んで［接続］する。初回は、開いた Edge で職場アカウントにログインする
3. ［作業フォルダ…］でファイルを書き込むフォルダを選ぶ。左のツリーでチェックしたファイルは、内容が依頼に添付される
   - 内容は送信の直前に読み込む。読めないファイル（画像など）があると送信を中止し、理由を表示する
   - ファイルの増減は、cow1 の画面に戻ると自動で反映される（F5 か、ツリーの右クリックメニューでも更新できる）
4. 依頼を書いて送信する。会話の最初の送信には回答ルールが付く（「回答ルールを付ける」）
   - 1 回に送れるのは 12,000 文字まで。`settings.json` の `maxPromptChars` で変更できる（要再起動。Copilot 側の上限は変わらない）
5. 応答にファイル提案があれば一覧に出る。ダブルクリックで差分を確認し、チェックしたものを［適用］する
   - 元のファイルは `<作業フォルダ>/.cow/backup/<日時>/` に退避される。［元に戻す（直前の適用）］で戻せる
6. 画面が変わって動かなくなったら、［診断］→［セレクタ診断］［画面調査］の結果を参考に `sites/m365-copilot.json` を直す
   （exe の隣にある `sites` フォルダのファイルを直せば、再ビルドは不要。アプリの再起動は必要）

### 回答ルールの選び方

［送信内容を確認…］の下の欄で、ファイルの受け取り方を選ぶ。会話の途中で切り替えると、次の送信に新しい回答ルールが付く。

| 選択肢 | 内容 |
|---|---|
| コードブロック形式 | ファイルの中身を、会話の中のコードブロックで受け取る |
| zip 形式 | ファイルを zip のリンクで受け取る。会話にコードが並ばない |

- zip のリンクがある応答は、cow1 が自動で受け取り、ファイル提案の一覧に出す。［適用］を押すまで作業フォルダには書き込まない
- 受け取っている間は、cow1 が開いた Edge で別のダウンロードをしないこと（保存先を一時的に変えるため）
- 画像などのバイナリは対象外
- 受け取れなかったときは、［診断］→［最後の応答を再解析］でもう一度試すか、自分でダウンロードした zip を［診断］→［zip ファイルから提案を読み込む…］で選ぶ

選択肢を増やすには、exe の隣にある `templates` フォルダに次の書式の `.md` ファイルを置き、アプリを再起動する。

```markdown
<!-- name: 画面に出す名前 -->
会話の最初に送る回答ルール
<!-- reminder -->
2 回目以降の送信に付ける短い念押し（この行と上の行は省略できる）
```

### 画像も送るとき

1. **cow1 が開いた Edge** の Copilot の入力欄に、画像を貼り付ける（Ctrl+V）。Edge では送信しない
2. 画像の縮小表示が出て、アップロードが終わるまで待つ
3. cow1 で依頼を書いて送信する。画像も一緒に送られる

画像を貼り付けた後に、cow1 の［新しい会話］は押さないでください。

## フォルダ構成

| パス | 内容 |
|---|---|
| `src/Cow.Browser` | `IBrowserDriver` と CDP の実装（外部依存なし） |
| `src/Cow.Core` | サイト定義、`CopilotSession`、応答の解析（`Proposals`）、作業フォルダ（`Files`）、差分（`Diff`）、設定、ログ |
| `src/Cow.App` | WinForms 画面 |
| `tests/Cow.Tests` | MSTest（開発時のみ） |
| `sites/` | サイト定義（セレクタなど）と模擬ページ |
| `templates/` | Copilot に送る回答ルール（`session-start.md` = コードブロック形式、`zip.md` = zip 形式） |
| `settings.json` | アプリ設定 |
| `LICENSE.txt` | ライセンス条項（exe の隣にもコピーされます） |
| `publish.ps1` | 配布用 zip を `dist/` に作るスクリプト |

## 配布用 zip の作成

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

`dist/` に次の 2 つができます（バージョンは `src/Cow.App/Cow.App.csproj` の `<Version>`）。

| ファイル | 対象 |
|---|---|
| `cow1-<版>-win-x64-standalone.zip` | .NET のインストール不要（ランタイム同梱、約 40 MB） |
| `cow1-<版>-win-x64-dotnet10.zip` | .NET 10 Desktop Runtime がインストール済みの環境用（約 0.2 MB） |

どちらも任意のフォルダに展開して `cow1.exe` を起動するだけで使えます。中身は `cow1.exe`・`settings.json`・`sites/`・`templates/`・`LICENSE.txt` です。

## ライセンス

MIT License（[LICENSE.txt](LICENSE.txt)）。AS-IS で提供し、無保証です。

- 作者: ytaiga444-gif
- Built with Claude Code (Anthropic)
- Copyright (c) 2026 ytaiga444-gif

Microsoft とは無関係で、Microsoft の承認も受けていません。「Copilot」は Microsoft Corporation の商標です。
