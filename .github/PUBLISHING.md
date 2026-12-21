# NuGet.org への公開

[`Publish to NuGet`](https://github.com/yutat23/denbun/actions/workflows/publish.yml) は、Windows と Linux の試験に合格した 3 パッケージを再ビルドせずに公開します。起動は手動です。通常の push、タグの作成、GitHub Release の公開では起動しません。

## 初回設定

1. GitHub の環境 `nuget` で、デプロイできるブランチを `main` のみに制限します。環境変数（Variables）`NUGET_USER` に NuGet.org のユーザー名を設定します。メールアドレスや API キーは入力しません。
2. NuGet.org にパッケージ所有者としてサインインし、[Trusted Publishing](https://www.nuget.org/account/trustedpublishing) で次のポリシーを作成します。

| 項目 | 設定 |
|---|---|
| Policy Name | `denbun-release`（任意の識別名） |
| Package Owner | `yutat23` |
| CI/CD Provider | GitHub Actions |
| Repository Owner | `yutat23` |
| Repository | `denbun` |
| Workflow File | `publish.yml` |
| Environment | `nuget` |
| Select Scopes | Push → Push only new package versions |
| Glob Patterns and Packages | `Denbun`、`Denbun.Emulator`、`Denbun.WebUI` を 1 行に 1 件ずつ |

公開ジョブだけが GitHub の OIDC トークンを使って短期間有効な API キーを取得します。[NuGet.org の設定方法](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)

## バージョンごとの手順

1. `Directory.Build.props` のバージョンと日英の変更履歴を確認し、`main` への push で [CI](https://github.com/yutat23/denbun/actions/workflows/ci.yml) を成功させます。実行の URL で `/actions/runs/` の直後にある数値が実行 ID です。[検証済みの成果物](../tests/Denbun.PackageTests/README.md) の保存期間は 30 日間です。
2. **Publish to NuGet → Run workflow** で `main` を選択し、`ci_run_id` に CI の実行 ID、`version` に先頭の `v` を除いたバージョンを入力します。`publish` のチェックを外して実行し、`verify` ジョブのコミットと対象ファイルを確認します。この段階では NuGet.org の認証や送信は行いません。
3. 公開する場合だけ、同じ実行 ID とバージョンで `publish` にチェックを入れて実行します。本体、エミュレータ、監視画面の順で未公開のものを送信します。ポリシーの設定が必要なのはこの段階です。
4. NuGet.org の検証が完了したら、公開ページと空のキャッシュからの復元を確認します。リリースタグは配布物の作成元コミットに付けます。

GitHub CLI からも実行できます。次の例は公開済みの初回プレビュー版の照合専用で、該当する CI 成果物の保存期間内だけ使えます。

```bash
gh workflow run publish.yml --ref main -f ci_run_id=50729936950 -f version=0.4.0-preview.1 -f publish=false
```

## 失敗した場合

- CI が失敗した場合や別のブランチ・ワークフローの実行を指定した場合は、検査で停止します。`candidate-*` は使えません。期限切れの場合は、公開するコミットの CI を全ジョブ再実行して検証済みの成果物を作り直します。
- 途中で送信が止まった場合は、NuGet.org への反映を待ち、同じ実行 ID とバージョンで検査からやり直します。既存のパッケージは NuGet.org の署名を除く全ファイルが一致したときだけ省略します。すべて一致した場合、公開ジョブは起動しません。
- 同じバージョンで内容や作成元が違う場合は送信前に停止します。実行 ID を確認し、内容を変更する場合は新しいバージョンを使用します。
