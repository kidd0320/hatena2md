# hatena2md

はてなブログのエクスポートファイルを、Astro で扱いやすい Markdown 群に変換する小さな CLI ツールです。

## 使い方

```powershell
dotnet run --project .\HatenaToAstro.csproj -- --input .\hatena\kidd0320.hatenablog.com.export.txt --output .\output\src\content\blog
```

## 変換内容

- 1投稿ごとに 1ファイルの `.md` を生成
- Astro で使いやすい frontmatter を付与
- `Draft` は `draft: true` に変換
- はてなの埋め込みカードは通常リンクへ変換
- はてな配下の画像は `.\output\src\assets\images` へダウンロード
- Markdown 内の画像URLは `../../assets/images/<filename>` に変換
- 画像、見出し、リスト、コードブロック、脚注、引用、表を Markdown へ変換
- コメント欄データは無視

## 生成先

既定の出力先は `.\output\src\content\blog` です。Markdown はこのディレクトリ直下に生成されます。

## バッチ実行

`convert-hatena-export.bat` をダブルクリックすると、`.\hatena\kidd0320.hatenablog.com.export.txt` から `.\output\src\content\blog` へ変換を実行できます。
