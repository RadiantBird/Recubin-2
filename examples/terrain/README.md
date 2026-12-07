# SmoothTerrain のサンプル

リポジトリのルートから起動します。

```powershell
dotnet run -- examples/terrain/SmoothTerrain.rcbn
dotnet run -- examples/terrain/Water.rcbn
```

- **SmoothTerrain** は山の上に Cube が載ります。Space で足元を掘ると Cube が落下します。起動時にセルのユーザーデータを標準出力へ表示します。
- **Water** は奥から Workspace の重力、斜め重力、無重力の水槽を並べます。Space で三つの壁に開口部を作ります。手前の無重力の水槽は水の位置を保ちます。

Space による変更は再生中の編集として保持されます。起動し直すと `Assets` の保存済み状態を読み込みます。

エディターで保存済みの地形を表示するには、シーンを引数に渡します。

```powershell
dotnet run --project editor/Recubin.Editor.csproj -- examples/terrain/Water.rcbn
```

保存・再読込、衝突、水量、休止は専用チェックで確認できます。GPU チェックは描画できる環境で実行します。

```powershell
dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --terrain
dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --terrain-render
```

## 大規模ダム決壊

```powershell
dotnet run -- examples/terrain/DamBreak.rcbn
dotnet run -c Release --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --dam-benchmark
```

Space でダム中央の開口部を作ります。水は段差を下り、緑の高台を回って奥の低地へ流れます。シーンの流動範囲は 128 × 29 × 48 セル、初期水量は満水セル 25,392 個分です。

ベンチマークは配布アセットの一時コピーで Space を入力し、決壊前・直後・後半の各 60 フレームと水の更新時間を計測します。水はシミュレーション上の物理 2 ステップに一度（30 Hz）、活動セル分の処理枠を追加します。描画計測では描画の合間で枠を消化し、活動セル数と繰り越した処理枠も表示します。フレーム時間にはソフトウェアによる待機を含みます。後半へ進める区間では描画を省き、水の更新だけを最大 1,200 回行います。安定しなかった場合は後半を流動中として集計します。低地への到達と整数単位での水量保存を検証します。

## 固体メッシュ生成ベンチマーク

```powershell
dotnet run -c Release --project tests\SourceChecks\Recubin.SourceChecks.csproj -- --solid-mesh-benchmark
dotnet run -c Release --project tests\SourceChecks\Recubin.SourceChecks.csproj -- --solid-mesh-benchmark C:\path\to\terrain.sterrain
```

配布済みの `SmoothTerrainTest.sterrain`、`PlanetWater.sterrain`、`DamBreak.sterrain` を使い、描画・GPU・物理・コライダーを通さず、`SolidMesh` の実キャッシュミスから `TerrainMesher.Solid` を計測します。各チャンクの操作数と割当量、全体時間、低頻度サンプリングによる段階時間を表示します。温状態では計測なし・カウンターのみ・段階タイマーありを交互に実行し、計測オーバーヘッドを比較します。段階時間はサンプリングによる推定値であり、独立して推定するため全体時間と一致するとは限りません。初回/JIT、JIT後のストアチャンクキャッシュ冷状態、温状態、密度編集後を分けます。冷状態は新しい `TerrainStore` 内のチャンクキャッシュが空という意味で、OSのファイルページキャッシュは消去しません。密度編集用ファイルとプロファイルCSVは一時ディレクトリに作成し、終了時に削除します。

## 惑星の中心重力

```powershell
dotnet run -- examples/terrain/PlanetWater.rcbn
dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --planet-water-render
```

Space を押すと、岩の球体を囲む 26 個の水塊が惑星の中心へ落ち、表面に薄い水層を作ります。水量は満水セル 1,482 個分です。自動チェックは露出した岩セル面の被覆率、液量保存、描画の変化を確認します。描画環境がない場合は `--planet-water` を使用できます。
