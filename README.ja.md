# ClipRack

ClipRackは、Windows標準のクリップボード履歴からテキストを表示し、編集・変換するWPFアプリです。

ClipRack本体はMIT Licenseで提供します。詳細は[LICENSE](LICENSE)を参照してください。依存パッケージのライセンスは[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)に記載しています。

## 動作環境

- Windows 10 バージョン1809以降
- .NET 10 SDK
- Windowsのクリップボード履歴が有効であること

## 起動

```powershell
dotnet run --project .\Clippy.csproj
```

アプリはシステムトレイに常駐して起動します。トレイアイコンまたは設定した呼び出しキーから画面を開けます。画面のテーマと言語は初期設定でWindowsの設定に従います。設定画面からライト／ダーク、英語／日本語を個別に指定することもできます。

## 機能

- Windows標準クリップボード履歴をカード形式で表示（テキストは書式付きも平文として最大3行程度、画像はサムネイル）
- 履歴カードの「⋯」ボタンや右クリックから、ClipRackを表示する直前に使っていたウィンドウへ貼り付け。書式付きテキストは書式あり／書式なしを選択可能。貼り付けでWindows履歴の項目は追加・削除・並べ替えしない
- 履歴メニューからテキスト編集・翻訳画面への読み込み、項目の削除が可能（画像項目ではテキスト編集・翻訳は無効）
- 「履歴を削除」で、Windowsでピン留めされた項目を残して履歴を一括削除
- 書式付きテキスト、HTML、XMLから平文を抽出
- 改行コードをCRLF、LF、CRに変換
- プレーンテキストだけのクリップボード内容をCRLFへ自動補正（書式付き、画像、未対応形式は変更しない）。設定のチェックボックスで有効／無効を選び、保存すると反映（初期値は有効）
- 連続する空行の整理、文字列または.NET正規表現による置換
- 順番を指定できるテキストマクロの作成・保存・実行。履歴カードの「⋯」ボタンや右クリックからも実行可能（テキスト項目のみ）
- Ollamaの`/api/generate`を使ったテキスト翻訳
- ライト／ダーク表示、使用言語、自動起動、呼び出しキー、ウィンドウ表示位置の設定
- 元の履歴項目を残し、マクロの結果は新しいクリップボード項目として追加

トレイ機能には[Hardcodet.NotifyIcon.Wpf](https://github.com/hardcodet/wpf-notifyicon)を使用します。ライセンス情報は[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)を参照してください。

設定とマクロは、以前のバージョンとの互換性のため `%LOCALAPPDATA%\Clippy` 以下にJSON形式で保存します。クリップボード履歴の本文はClipRack独自の保存領域に保存しません。

## ビルドとパッケージ作成

PowerShellから実行します。バージョンは`Clippy.csproj`から読み取ります。

```powershell
.\scripts\build-release.ps1
.\scripts\build-installer.ps1
```

アプリ実行ファイル、インストーラー、アンインストーラーに署名するには、`CODESIGN_CERT`を設定して`-Sign`を指定します。PFX/P12証明書を使う場合は、必要に応じて`CODESIGN_PASSWORD`も設定します。

```powershell
.\scripts\build-installer.ps1 -Sign
```

成果物は`artifacts\publish\win-x64`と`installer_output`に作成します。バージョンを変更するときは[docs/version-update-checklist.md](docs/version-update-checklist.md)を確認してください。

## 制限事項

- 画像処理は後続段階です。
- 翻訳は単独機能で、マクロの処理には追加できません。
- 複雑なHTML/XMLでは、意味的な空白や改行を保持できない場合があります。
- 変換結果がWindows標準履歴に登録されたかは、履歴タブで確認してください。
- 改行補正はクリップボード更新後に行います。補正後の文を登録したあと、補正前の文をWindows履歴から削除します。補正前の文が見つからない場合や削除できない場合は、両方が残ります。
- Windows標準履歴APIの動作とOllama接続は、対象システムでの手動確認が済んでいません。

See [README.md](README.md) for the English version.
