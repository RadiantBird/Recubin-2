# Recubin 2 仕様書

更新日: 2026-12-10

この文書は、現時点のソースコードと実装時に合意した動作を整理した開発用の基準です。バグ修正時は、既存の挙動を変更する前にこの文書と照合します。「現状の制限」は今後の設計判断の対象であり、永続的な仕様を意味しません。

## 基本構成

- C# / .NET 11、namespace は `Recubin`。
- `source/Core`: エントリーポイント、座標・色などの基本型。`source/Instances`: Instance 階層。`source/Service`: 描画、物理、User などのサービス。
- `Main()` がメインループを所有する。入力、物理、描画のサービスに独立したメインループを設けない。
- エンジンの NuGet 直接依存バージョンは `Recubin-2.csproj` に固定する。SDL3、bgfx、BepuPhysics2、ImGui.NET、miniaudio、StbImageSharp、Luau のバインディング、YamlDotNet、Roslyn を参照する。参照の存在は、すべての機能の実装完了を意味しない。
- エンジンのウィンドウは SDL3 を使う。Windows は Direct3D 12、Linux x64 は X11 または Wayland 上の OpenGL を使う。Linux のビルドでは GLSL シェーダーを生成し、Wine を必要としない。
- エディターの土台はソリューション内の独立した `editor/Recubin.Editor.csproj`。エンジンと同じ .NET 11 を使い、Windows と Linux 向けの Avalonia.Desktop をバージョン固定で参照する。

## Instance と親子関係

- `Instance.Parent` の設定・変更・解除に伴い、旧親・新親の `Children` が更新される。`Children` は名前をキーとする辞書を内部に持ち、外部には読み取り専用ビューとして公開する。
- 同じ親の下に同名の子は置けない。名前変更時も親の辞書キーを更新する。同名衝突、循環参照、null の名前は警告して拒否し、元の状態を保持する。
- `Destroy()` は自身を親から外し、直接の子を切り離す。子孫を再帰破棄しない。`Service` とその派生型の通常の `Destroy()` は警告し、破棄を拒否する。
- `InterDestroy()` は内部用で、通常の `Destroy()` のオーバーライドを経由せず同じ切り離し処理を行う。破棄済み状態の記録や再利用禁止は現在実装されていない。

## 座標と Model

- 3D のワールド座標は右手座標系。回転が恒等のカメラでは +X が右、+Y が上、−Z が前方。Direct3D と OpenGL でワールド座標の向きは共通で、投影後の深度範囲は描画バックエンドに合わせて調整する。
- `CFrame` は位置 `Vector3` と回転 `Quaternion` を持つ mutable な値型。回転は設定時に検証・正規化し、ゼロまたは非有限の Quaternion は受け付けない。`default(CFrame)` は恒等変換として扱う。
- `A * B` は B を適用してから A を適用する。`CFrame * Vector3` は点を変換し、`Inverse()`、`ToWorldSpace()`、`ToObjectSpace()` を提供する。
- `Spatial.CFrame` と `Position` はローカル、`WorldCFrame` と `WorldPosition` はワールド座標。基準となる親は、`Folder` などを飛ばした最も近い `Spatial` 祖先。ワールド座標への代入は親座標系に変換する。
- `Spatial.CFrame` はプロパティ。部分的な変更はローカル変数へコピーして再代入するか、位置だけなら `Position` を使う。代入はモデル中心の更新を通知する。
- `Model` は `Spatial` を継承する。`PrimaryCube` はモデルの子孫の `Cube` のみ指定可能で、指定時はそのワールド位置をモデル中心とする。未指定時は子孫 `BaseCube` の質量加重平均を中心とする。対象がなければ現在位置を維持する。
- `Model` と `PrimaryCube` は C# Source から利用できる。レイが子の Cube に当たったときは `Parent` をたどって所属する Model を探せる。
- 子の追加・削除、座標・サイズ・形状・材質変更、`PrimaryCube` の変更で中心を更新し、中心更新の前後で子のワールド変換を保つ。モデルの回転は `CFrame` に保持する。

## 形状と描画

- `CubeType` は Block、Ball、Cylinder、Wedge、CornerWedge。基本メッシュは原点中心、各軸の基本サイズ 1。頂点位置・法線・UV・三角形インデックスを生成する。
- Block は面ごとに頂点と UV を分ける。Ball は球面 UV。Cylinder は側面とキャップの UV を持つ。Wedge と CornerWedge も面ごとに UV を持つ。メッシュの表面は外向きの頂点順序。
- `BaseCube.Color` は `Color3`、`Transparency` は 0〜1 に制限され、描画時のアルファは `1 - Transparency`。色・アルファを `Color4` としてシェーダーへ渡す。
- `RenderEngine` は Workspace 以下の Cube 参照をキャッシュし、関係するツリー変更時に再構築する。CFrame や Size の変更だけではツリーを再探索しない。
- 描画用メッシュと GPU バッファは形状ごとに共有する。各 Cube のワールド変換と Size を描画時に適用し、深度テストとカリングを使う。GPU リソースは終了時に解放する。
- 半透明は不透明物体の後にカメラからの距離で並べて合成する。交差する半透明形状などで厳密な描画順は保証しない。

## 物理と単位

- 公開座標・サイズ・重力の長さ単位は stud。20 studs = 1 m。BepuPhysics との境界では位置、寸法、重力、移動・ジャンプ速度をメートル基準へ変換し、結果を stud に戻す。
- `BaseCube.Material` は Plastic、PlasticBrick、Wood、Rock、Metal の物理材質を選び、密度から質量を算出する。球・円柱・楔形は形状体積を使う。Terrain の Rock、Soil、Concrete も材質別の衝突面に分け、BaseCube と Terrain の接触にそれぞれの摩擦を適用する。TerrainMaterial.None は Rock の物理値を使う。接触摩擦は 2 材質の平均、最大回復速度は大きい側（初期値 2 m/s）、ばね設定は全材質共通（初期値 30 Hz、減衰 1）を使う。密度は Plastic 0.13125、PlasticBrick 0.060125、Wood 0.0625、Rock 0.3375、Metal 0.98125、Terrain Soil 0.20、Concrete 0.30 kg/stud³。摩擦係数はそれぞれ Plastic 0.45、PlasticBrick 0.45、Wood 0.55、Rock 0.75、Metal 0.40、Soil 0.70、Concrete 0.65。
- `Workspace.Gravity` の既定値は `(0, -196.2, 0)` stud/s²。重力は固定のワールド Y 軸に限定しない。
- Workspace 以下の `BaseCube` を剛体として扱い、物理演算にはワールド座標を使用する。`Cube` は指定された形状、その他の `BaseCube` は Block 形状を使う。`Anchored` は静的物体としてシミュレーションから動かない。明示的な位置変更は次回の同期で反映する。
- 円形断面の Cylinder は Bepu の `Cylinder` を使用する。楕円断面は上下各 12 点の凸包で近似する。それ以外は描画メッシュの頂点を使う凸包。サイズ・形状・固定状態の変更時は剛体を作り直す。
- 物理はシミュレーション時間で固定刻み 1/60 秒進む。`Main()` が実時間を蓄積し、1 回のループで最大 8 刻みまで進める。上限を超えた整数刻みは破棄し、端数は保持する。`--time-scale <正の有限数>` は既定 1 で、メイン更新・Source の `Sleep`・キャラクター入力・物理・水を同じ倍率で進める。描画と Watchman の Heartbeat は実時間に従う。旧 `--hz` オプションは廃止する。再生の描画は別の周期で平均 30 Hz を上限とする。GPU で最新と直前のシーン画像を合成して動きに残像を付ける。GUI と、実際の描画間隔から算出する FPS・最大フレーム間隔の表示は、その後に描画する。`--skip-water` を指定した再生では、実行中の地形の未処理セル訪問が合計 2,048 件以上になると描画を 1 Hz に落とし、水の処理に空き時間を使う。水の初期読み込みと活動セルがすべてなくなるか流動が停止したら、次の描画をすぐに行い通常の周期に戻す。入力・物理・水の更新周期は維持する。衝突には `CanCollide` を使用する。
- 現状、剛体を作り直すと速度は引き継がれない。複数 Cube を一体化する物理アセンブリや `CanTouch` の通知処理は未実装。
- `VectorForce` は同じ Workspace に属する `Target`（`BaseCube`）の重心に、固定ステップごとに力を加える。`Force` は kg·stud/s² のワールドベクトルで、既定値はゼロ。`Direction` を設定するとそのワールド方向に `Force` の大きさを適用する。`TargetPosition` を設定すると `Direction` より優先し、各ステップで対象のワールド位置から指定座標への方向を求める。ゼロ方向、目標との位置一致、参照未設定、固定された対象では力を加えない。複数の `VectorForce` の作用は加算される。

## Workspace のレイキャスト

- `Workspace.Raycast(Vector3 origin, Vector3 direction, RaycastParams? @params = null)` は、ワールド座標の `origin` から `origin + direction` までの線分上で最初に交差する表面を返す。始点と終点を含み、形状の内側からも表面に当たる。ゼロ長または未命中では `null` を返し、入力または終点が非有限なら `ArgumentException` をスローする。
- 対象は、最も近い Workspace が呼び出し元である `BaseCube` とファイル割り当て済みの `SmoothTerrain`。`Cube` は形状別メッシュ、その他の `BaseCube` は Block 形状を使う。`CanCollide` と `CanTouch` は判定に影響しない。地形はゲームスレッド上の最新の固体と液面を使う。
- `RaycastParams.Include` と `Exclude` は、指定した Instance 自身と子孫に適用する。`Include = null` は対象を絞らず、空リストはすべてを対象外にする。両方に該当する場合は `Exclude` が優先される。`IgnoreLiquids` は既定で `false`。`true` では水とカスタム液体をすべて通過する。
- `RaycastResult` は `Instance`、ワールド座標の `Position`、外向きの単位法線 `Normal`、stud 単位の `Distance`、液面を示す `IsLiquid` を持つ。
- `dotnet run -- examples/raycast/Raycast.rcbn` で検証用シーンを開く。矢印キーで照準を動かし、左クリックで画面中央に向けて発射する。Cube に当たると赤くなり、固体地形に当たると着弾点に穴があく。再起動すると初期状態に戻る。数値チェックは `dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --raycast` で実行する。

## 音声

- `Sound` は MiniAudio で再生する。親の階層に `Spatial` がある場合はそのワールド位置を使い、それ以外は2D音として再生する。`IsPlaying` は実際の再生中に true を返し、停止・再生終了後は false を返す。

## User、Humanoid、Camera

- `CharacterMotor` は親の動的 `Cube` を `Up` に対して直立させ、歩行・空中・着地中の転倒を防ぐ。進行方向は接平面へ投影して保ち、衝突由来の角速度は物理更新ごとに除去する。NPC の描画部品は既存の `Model.PrimaryCube` に追従させる。

- `User.Character` は Model、`User.Camera` は Camera を参照する。`UpVector` の既定値はワールド `(0, 1, 0)`。
- `User.GravityCenter` は省略可能なワールド座標。設定すると、中心から Root への外向き方向を Humanoid の姿勢、歩行、ジャンプ、Character カメラの上方向に使う。カメラの周回オフセットは上方向の変化に合わせて回転する。未設定または Root が中心にある場合は `UpVector` を使う。剛体への力は個別の `VectorForce` で設定する。
- `GravityCenter` を持つ Free カメラは、カメラ位置から見た中心の反対方向を上下の基準とする。Q/Eはその方向に移動し、移動に伴う基準方向の変化に視線を追従させる。中心では `UpVector` を使う。
- 再生時の Character カメラは、Root と希望のカメラ位置の間に固体地形か衝突可能な物体がある場合、その手前まで寄る。遮蔽物がなくなると希望の距離に戻る。プレイヤーと `GravityCenter` がある場合、FPS表示に Root のワールド座標と重力中心からの相対座標を表示する。
- `Humanoid` は同じ親 Model の直接の子である `Root` という名前の Cube を対象とする。User は最初に見つけた Humanoid をキャッシュし、Character の子構成が変わると再検索する。
- Root の上方向を `UpVector` に合わせ、上方向まわりの回転は許可する。補正は `WorldCFrame` を通し、Root の線速度を変更せず、傾き方向の角速度を制限する。固定された Root は操作しない。
- `Camera.Mode` は `Free`、`Character`、`Programmable`。既定は Free。移動速度と回転速度は Camera が保持する。`LocalRotationOption` は X/Y/Z 別にローカル軸かワールド軸かを選び、既定はすべてローカル。
- Free: WASD で現在の姿勢を基準に前後左右、Q/E で下/上、矢印キーで回転。ウィンドウのキーボードフォーカスが必要。
- Character: Character と Root があるとき、`UpVector` を基準に Root の周囲を矢印キーで周回する。WASD はカメラの視線を Root の上方向に垂直な面へ投影した方向に移動力を加える。Root の前方向もカメラの視線に沿ってヨー回転する。Character または Root がない場合は Free と同様に操作する。
- Space を押した瞬間、正規化した `UpVector` 方向へジャンプの力積を一度加える。接地判定はないため、空中でも押し直せば再ジャンプできる。Programmable は User によるカメラ操作を行わない。

## 照明と天球

- `Material.Neon` の Cube と `TerrainMaterial.Neon` の露出面は、`Color` で自己発光し、同じ色で周囲を照らす。地形メッシュは各軸8セルの領域ごとに発光面を集約する。通常の照明枠に加えて最大8個のNeon光源を視錐台とカメラ位置から選ぶ。到達距離は4〜20 studで、Neon光源の影は生成しない。物理特性はCubeでPlastic、地形でRockに従う。

- Workspace の子孫から最初に見つかる `Lighting` の設定を使う。別の Workspace に属する光源や Lighting はその Workspace の設定に従う。Lighting を置かない場合の既定値は白の環境光（強度 0.25）、影有効、マップ解像度 512、影の距離 60 stud、深度バイアス 0.0002。
- PointLight、SpotLight、DirectionalLight は Spatial。Model を含む Workspace 内の任意の親の下に配置できる。光源は `Source` に通常の C# クラス `LightSource` を保持する。既定値は白、強度 1、有効、影あり。点光源とスポットライトの `Range` は stud 単位で既定値 20。距離減衰は範囲の境界でゼロになる。
- SpotLight と DirectionalLight の `Direction` はローカルの光の進行方向（既定値 −Z）。`Rotation` は同じ方向を表す `Vector2` で、X が +Y 軸まわりの yaw、Y が +X 軸まわりの pitch、単位は度。描画では Spatial のワールド回転を適用する。SpotLight の `ConeAngle` は円錐の全開き角で、既定値 45 度。描画時は 1〜179 度に制限する。
- Planet はカメラ移動に追従する天球上の球として、シーンの背景に描く。ワールド原点からの位置ベクトルで方向を指定し、原点の場合は −Z とする。`Color` は天体の表示色、`AngularDiameter` は見かけの直径（度、既定値 2）。`Source.Enabled` を有効にすると天体方向から平行光として照らす。天体には剛体を生成しない。
- 環境光に、ツリー順で最大 8 個の有効な光源の拡散光を加算する。影を生成する各光源にシャドウマップを割り当て、点光源には 6 面を使う。GPU の上限とアトラス全体の 4096 ピクセル上限に収まるよう、面の解像度を 16〜2048 の範囲で制限する。`ShadowDistance` はカメラから影を適用する距離、`ShadowBias` は深度比較に加えるバイアス。半透明の Cube は影を受ける。影を落とすのは不透明な Cube。ツリーの走査は構成変更時に限り、光源の設定・座標や遮蔽物の移動は次の描画に反映する。
- シーンファイルと Properties に Lighting、PointLight、SpotLight、DirectionalLight、Planet を登録する。光源の `Color`、`Brightness`、`Enabled`、`CastShadows` は平坦なプロパティとして扱う。Planet の光源色は `LightColor`。SpotLight と DirectionalLight の向きは `Direction: [x, y, z]` または `Rotation: [yaw, pitch]` で指定できる。保存時は `Direction` を使い、Spatial のクォータニオンは `CFrameRotation` に保存する。

## SmoothTerrain

- 手続き型生成器は `EnumerateSolidMeshCandidates` で基礎地形の密度境界がある描画候補を返せる。編集済みチャンクと、その境界を共有する隣接チャンクはエンジンが別途候補に加える。全セルが空の変更チャンクも含む。
- `SmoothTerrain` は `Resource` を継承し、最も近い Workspace に属する。グリッドの原点 `Origin` はワールド座標。整数のセル座標を密度サンプル位置とし、セル幅はデータ作成時に stud で指定する。既定値は 1 stud。
- `GetVoxel` / `SetVoxel`、直方体・球の `GetVoxels` / `SetVoxels`、`Carve` / `Fill` / `SetMaterial` を提供する。直方体の上下限は両端を含む。球は中心セルからの距離で判定する。密度は −1〜1 で、正を固体とする。未作成セルは密度 −1、液量ゼロ。固体の材質・色と、液体の種類・充填量を独立して保持する。未定義の 16 ビット液体 ID はゲームが使用できる。
- `SetUserData<T>` / `TryGetUserData<T>` / `RemoveUserData` はセルに疎な型付き JSON を保持する。スキーマ ID はゲームが付与する。保存前に指定した型で往復できることを検証し、シリアライズ失敗時は以前の値を維持する。
- `Voxel.UserData` は生成チャンクと編集チャンクに含まれるゲーム用の16ビット値。既定値は0で、エンジンは材質・描画・物理の判定に使わない。`.sterrain` では非ゼロの値を含むチャンクにだけユーザーデータ領域を追加し、従来のチャンクは0として読み込む。
- `.rcbn` には `FilePath`、`Origin`、`FluidGravity`、`FluidGravityCenter` を保存する。`Assets` 直下に置く `.sterrain` は SQLite 形式で、16³ セル単位の圧縮チャンク、座標索引、疎なユーザーデータを持つ。ボクセルチャンクは地形ごとに最大 1,024 個まで LRU キャッシュに保持し、更新済みチャンクはキャッシュからの退避時または保存時に圧縮する。`CreateData` は新規ファイルを作成し、`Save` は保留中の編集だけを一括保存する。失敗や保存競合では編集を維持する。`DiscardChanges` で保留分を捨て、次のアクセスで開き直す。ファイル未割り当てでのデータ操作は例外。ファイル参照を変える前に編集を保存または破棄する。
- 固体は Marching Tetrahedra と密度勾配でメッシュ化し、隣接チャンクでサンプルと境界を共有する。描画用の固体・液面メッシュは、メインスレッドで取得した読み取り専用チャンクスナップショットを使ってバックグラウンドで生成する。描画スレッドは完成メッシュの GPU 転送と差し替えを行う。キュー内・処理中・完了済みの同一チャンク生成を重複させず、カメラ移動で GPU バッファが退避されても最新世代の CPU メッシュを再利用する。編集世代が変わった生成結果は破棄し、差し替えが完了するまでは既存メッシュを描画と影に使う。表示範囲の候補探索はカメラ位置に近い X 断面から進め、同距離ではカメラ前方側を先に調べる。メッシュ生成キューは表示中の固体、表示中の液面、カメラ前方の固体、その他の順に優先し、各群ではカメラから近いチャンクを先に処理する。距離にかかわらず最高解像度のメッシュを描画する。固体は照明と影に参加し、液体は半透明で表示する。表示中の液面チャンクを優先し、生成済みの液面は 150 ms 間隔で変更をまとめて反映する。液面の生成・転送は、空の結果も含めて 1 描画につき最大 2 チャンク。固体と共通の GPU 転送枠は液面に先に割り当てる。描画用メッシュの GPU 転送・差し替えおよび生成依頼は、1 描画あたり最大 2 ms の時間枠と件数枠を共有し、残作業は次の描画へ繰り越す。液面は、重力に沿った局所水位と濡れた領域から半セル間隔で生成し、地形の密度境界で切り取る。隣接チャンクで境界サンプルと法線を共有する。無重力の水と孤立した液体セルはセル単位で形状を生成する。描画とレイキャストは同じ液面メッシュを参照する。移動剛体の近傍には最高解像度の Bepu メッシュを静的形状として登録する。複数チャンクの衝突メッシュは描画用メッシュ生成キューとは独立した先読み経路で構築し、ゲームスレッドで登録する。範囲外になったコライダーは物理空間から外し、地形ごとに最大 32 個の構築済み形状を再利用用に保持する。再生時の空き時間には、移動剛体の約 100 ms 先までの範囲と周囲 4 stud に入るチャンクの衝突形状を背景で先読みし、予測移動経路に近い順に同じキャッシュへ保持する。必要な時点で先読みが未完了なら同期構築する。初回の同期と先読みでは標準のツリー構築を使い、近傍コライダーの同期が始まった後の同期構築では、同じ三角形を順に挿入してツリーを整える。固体メッシュは変更セルを参照するチャンクを無効化する。密度が変わった場合は影響を受けた衝突形状のキャッシュも破棄し、次の固定ステップ前に必要な形状を更新する。
- 液体はアセットで指定した閉じた範囲内を移動する。液量は 16 ビット整数で保持し、30 Hz の固定周期で活動セルを更新する。活動セルは通常・優先の FIFO で重複なく管理する。地形編集で起きたセルと新たに水が届いたセルを優先し、両方に作業があれば 4 回に 1 回は通常キューを処理する。30 Hz の周期ごとに、その時点で活動中の全セルに対する処理枠を追加する。メインループは描画までの空き時間を使い、水を最大約 6 ms の単位で処理する。メイン更新が定刻なら次の更新を最大 1 周期ぶん待たせられる。すでに更新が遅れている場合は更新を優先する。処理しきれなかった枠は次周期へ繰り越し、活動セルがなくなれば解消する。時間枠とセル数に余裕があり、実測で並列が有利な場合は、セルバッチを Octree で空間順に並べ、セル数が均等な範囲に分けて並列に移動候補を計算する。小さいバッチや直列の方が安価な場合は直列で処理する。並列度は実行環境が使える論理 CPU 数以下とする。地形の読み込みと水量の確定はゲームスレッドで行い、別の移動が先に触れたセルは最新の値で再計算する。キャッシュ退避やバッチの確定処理は時間枠を超過する場合がある。異なる液体は混ざらない。液体のあるセルを `Fill` で固体化する前に明示的に排水する。`FluidGravity` の `null` は Workspace の重力、ゼロは流動停止を表す。`FluidGravityCenter` にワールド座標を指定した場合は水に中心重力を使う。隣接セル間の中心距離の差で流動を計算し、液面の形状は中心からの距離に合わせる。この設定は剛体の重力には適用しない。1 回の移動量が 164 単位（満水セルの約 0.25%）未満の均しは休止する。重力方向へ移動して空のセルに達する場合、送り側を空にする場合、または受け側を満たす場合は、しきい値未満の水も移動する。有効な移動がないセルは休止し、近傍の流動、地形・液量の編集、重力変更で再評価する。エディターでは保存状態を描画し、流動は再生時に進む。

固体セルの編集後は、再生成と GPU 転送を待つ間も既存のチャンクメッシュを描画と影に使用する。変更世代を含むスナップショットからバックグラウンドでメッシュを生成し、現行世代と一致した結果だけを描画スレッドで転送・差し替える。最新の形状が空なら既存のメッシュを取り除く。

## シーンファイル (.rcbn v2)

- `dotnet run -- scene.rcbn` でシーンを起動する。引数なしではデモを起動する。起動するシーンには `Application` 直下に一つの `Workspace` が必要。操作には直下の最初の `User` を使い、カメラはその `Camera` 参照、直下の最初の `Camera`、既定カメラの順に選ぶ。
- UTF-8 の単一 YAML 文書に `recubin.type: scene`、`recubin.version: 2`、`Application` を指定する。 `Children` の各項目は `ClassName` と任意の `Name`、`Properties`、`Children` を持つ。名前を省略するとクラス名を使う。ルートの `Properties` は空または省略とする。
- 読み込み対象は Instance、Workspace、Folder、Resource、Source、Spatial、Model、BaseCube、Cube、MeshCube、Illusion、Humanoid、Camera、User、ScreenGui、Frame、TextLabel、TextButton、および「照明と天球」に記載の 5 クラス。既存クラスで読み込める値は Workspace の Gravity、Spatial の Position と Rotation、BaseCube の Size・Material・Color・Transparency・Anchored・CanCollide・CanTouch、Cube の Shape、Camera の Mode・MoveSpeed・RotationSpeed・LocalRotationOption、User の UpVector。省略時はクラスの既定値を使う。
- 位置・重力・サイズ・上方向は `[x, y, z]`、色は `[r, g, b]`、回転はクォータニオン `[x, y, z, w]`、LocalRotationOption は真偽値の `[x, y, z]` で指定する。位置と回転はローカル変換として合成する。Model の中心は既存の規則で更新され、子のワールド変換は保たれる。
- Model の PrimaryCube と User の Camera・Character は、`/Workspace/Character/Root` のように Application 直下から名前をたどる。名前中の `~` と `/` はそれぞれ `~0` と `~1` で表す。参照は全インスタンスの構築後に解決し、省略または `null` で未設定にできる。旧バージョン、同じ親の下の同名、未対応クラス・プロパティ、無効な参照などは読み込みエラーとする。
- `VectorForce` は `Target` を同じ参照形式で保存する。`Force`、`Direction`、`TargetPosition` は `[x, y, z]` で指定し、`Direction` と `TargetPosition` は省略または `null` で未設定にできる。Explorer から追加し、Properties で編集できる。
- User の `GravityCenter` は `[x, y, z]` で指定し、省略または `null` で未設定にできる。
- 内部サービスの FileManager が読み込みと Windows のファイル選択を担当する。読み込み検証は不正値を受け付けず、構造上続行できる範囲で複数エラーを行・列番号とともに集約する。保存は同じ `.rcbn` v2 形式でファイルに書き出す。

```yaml
recubin:
  type: scene
  version: 2
Application:
  Properties: {}
  Children:
    - ClassName: Workspace
      Children:
        - ClassName: Cube
          Name: Floor
          Properties:
            Position: [0, -1, 0]
            Size: [30, 2, 30]
            Anchored: true
```

## C# Source

- `Source` は `Resource` を継承する。`Resource.FilePath` は外部ファイルを参照し、C# API では絶対パスまたは空文字列を受け付ける。`.rcbn` と Properties ではシーンファイルのフォルダーを基準にした相対パスか、実行する OS の絶対パスを指定できる。相対パスの区切りには `/` を使える。Save As は同じ参照先への相対パスを保存先から計算し、相対化できない場合は絶対パスを書き出す。
- エンジンはシーンの読み込みと Workspace の検証後、物理・描画の初期化前に Source をツリー順で一度ずつ実行する。起動時のツリーを対象とし、実行順が来るまでにシーンから外れた Source はスキップする。エディターで開く操作はシーンの復元と編集を行う。
- 各 Source は参照先の単一 `.cs` を Roslyn でメモリ上にコンパイルする。.NET 標準ライブラリと Recubin の公開 API を利用できる。グローバル名前空間の `Source` に `public static void Run(Workspace workspace, CancellationToken cancellationToken)` を定義し、`new Cube { Parent = workspace }` のように既存 API を使う。
- `Run` はゲームスレッドで同期的に呼ばれる。Source は `var app = (Application)workspace.Parent!;` で既存の Application を取得し、`app.StartTask(Func<Task>)` で非同期処理を開始・登録できる。並行処理をまとめる場合は登録した Task 内で `Task.WhenAll` などを await する。登録済みの Task が通常の await で捕捉した継続は、入力・物理・描画の前の再開フェーズでゲームスレッドに戻る。
- `app.Sleep()` と `app.Sleep(0)` は次のフレームまで待機する。正の値は単調時計でその秒数が経過した後の再開フェーズまで待機する。負の値、NaN、無限大はエラーとする。`app.IsRunning()` はエンジンが再生中かを返す。
- Source 停止時は Run に渡したトークンをキャンセルし、保留中の Sleep もキャンセルする。登録した Task とキャンセル処理が終了すると、ロードコンテキストのアンロードを要求する。再生終了時には最大 1 秒間、協調的な後処理を進める。終了時に処理が残る場合は診断を出す。生成済みの Instance は通常のツリー規則に従う。
- 直接 CPU を占有する処理はゲームスレッドを停止させる。標準 C# の `Task.Run` や `ConfigureAwait(false)` を明示的に利用するコードでは、ゲームスレッドに戻るまでツリー操作を避ける。未登録で待機もされていない Task は Source のライフサイクル管理の対象外とする。
- ファイルの読み込み、コンパイル、エントリーポイント、実行のエラーは、Source 名とファイルパスを含めて標準エラーに出力する。コンパイルエラーにはソース上の位置と診断 ID が含まれる。エンジンは後続の Source と描画を続ける。Source は信頼できる C# ファイルを実行する機能である。
- `dotnet run -- examples/source/SpawnCube.rcbn` でサンプルを再生できる。エディターから確認する場合は同じシーンを開いて Play を押す。再生ウィンドウに青い Cube が表示される。

## Source の入力

- `Application.IsKeyDown(Key)` と `Application.IsMouseButtonDown(MouseButton)` は再生ウィンドウの押下状態を返す。`Key` はキーボード配列に依存しない物理キーで、`MouseButton` は左右・中央・サイドボタンを持つ。
- `app.KeyPressed += OnKey;` のように `KeyPressed`、`KeyReleased`、`MouseButtonPressed`、`MouseButtonReleased` を購読し、`-=` で解除できる。Source のゲームスレッドで状態更新後に発火し、キーリピートは Pressed に含まれない。フォーカス喪失時は押下中の入力を解除し、Released を発火する。
- `MousePosition` はウィンドウ内の SDL 論理座標で右・下が正。`MouseDelta` と `MouseWheelDelta` は各フレームの累積量で、次の入力処理の開始時にゼロへ戻る。ホイールの向きは SDL の通常方向に揃える。
- 入力コールバックが例外を投げても、同じイベントの後続コールバックは実行される。購読中は Source が有効であり、Source 停止時に購読を解除する。コールバックが開始した `app.Sleep()` は次フレームに再開する。

## ゲーム内 GUI

- ScreenGui は画面を基準にし、Enabled で子孫の表示と操作を切り替える。Frame、TextLabel、TextButton は GuiObject で、Position と Size は直近の GUI 親または画面の幅・高さに対する比率 [x, y]。Visible は子孫にも適用される。Folder などを挟んでも親 GUI の矩形を使い、ScreenGui を持たない要素は描画しない。
- BackgroundColor、BackgroundTransparency、Visible を編集できる。文字要素は Text、TextColor、TextSize を持ち、文字サイズは高さ 720 ピクセルを基準に画面の高さに比例する。表示・入力順序は Instance ツリーの順で、後の要素が前面となる。背景と文字は bgfx で 3D シーンに重ねる。日本語対応のシステムフォントが見つかれば使用し、見つからない場合は ImGui の組み込みフォントを使用する。
- TextButton.Clicked は左ボタンを最前面の同じボタン上で押して離したときに発火する。フォーカス喪失は押下をキャンセルする。Source からの購読は Source を有効に保ち、停止時に解除する。入力座標は SDL の論理座標とし、描画は実ピクセルに合わせる。
- エディターでは Explorer から GUI を追加・選択でき、Viewport 上でも選択できる。選択した GUI の枠内をドラッグして移動し、8 個のハンドルでサイズ変更する。画面と他の表示中 GUI の端・中心へ 6 論理ピクセル以内でスナップし、ガイドを表示する。Esc、フォーカス喪失、キャプチャ喪失、ビューポートのサイズ変更でドラッグを取り消す。Properties の編集と .rcbn の保存・再読み込みに対応する。
- examples/gui/GuiDemo.rcbn はパネル、文字、ボタンを配置し、Source のクリックイベントで表示を更新する。自動確認は dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --gui、同じコマンドの --gui-render、および dotnet run --project tests/GuiEditorChecks/Recubin.GuiEditorChecks.csproj で実行する。--gui-render は GPU のオフスクリーン描画を必要とする。
## Watchman

- エンジンは Source を開始する前に独立した .NET 実行ファイル Watchman を起動する。ゲームスレッドは再生の進行に合わせ、標準入力パイプへ250 ms 以上の間隔で Heartbeat を送る。Watchman は 7 秒途絶えると対象のエンジンプロセスを強制終了し、診断を標準エラーへ出す。正常終了や監視先の消滅では Watchman も終了する。エディターとエンジンは別プロセスで動く。
- `dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj -- --watchman` で正常 Heartbeat と停止検出を、同じコマンドの `-- --watchman` を省いた実行で Source とスケジューラーを確認できる。

## エディター

- 起動時は SDL3 で `intro.png` をプライマリ画面の中央に表示する。Avalonia のエディターウィンドウが開くと自動で閉じる。

- `dotnet run --project editor/Recubin.Editor.csproj -- scene.rcbn` でエディターを起動する。パスを省略して Toolbar の Open からシーンを開くこともできる。初回・Open・Reload の読み込みに失敗した場合は検証エラーを一覧表示し、全文をクリップボードへコピーできる。Play が失敗してエンジン診断が出た場合も全文を同じ形式で表示し、コピーできる。Frame は選択した Instance またはシーンを表示範囲に収める。Play は保存済みのシーンを別プロセスで再生する。未保存の変更は Save してから再生する。Stop または再生ウィンドウを閉じると再生が終了する。Explorer と Viewport は編集用のシーンを表示する。
- Explorer は読み込んだ Application とその子を表示する。起動直後は空。Viewport は Application 直下に Workspace が一つあるときに、既存レンダラーでシーンを描画する。左右のドック位置、分割幅、タブ表示を変更できる。
- 空の Viewport の「or make a template scene」から未保存のシーンを作成できる。Application 直下に Workspace、Camera、Camera を参照する User を置く。Workspace には Lighting と平行光、および位置 `(0, -16, 0)`、サイズ `(2048, 32, 2048)`、`Anchored = true` の Baseplate を置く。最初の Save または Save As で保存先を選ぶ。
- Viewport をクリックしてフォーカスすると、プレビュー用カメラは常に Free モードで操作できる。WASD で移動、Q/E で下降・上昇、矢印キーで回転し、Ctrl+←/→ でカメラの Z 軸まわりに回転する。シーンのカメラモードに関わらず、操作の対象はプレビュー用カメラで、シーンのカメラやキャラクターは書き換えない。
- Windows のエディターは Direct3D 11 の DXGI 共有テクスチャを優先する。共有テクスチャを二重化し、各テクスチャの合成完了後に再利用することで、合成待ちの間も次のフレームを送信する。ツールバーには直近約1秒に完了したビューポート更新の FPS を表示し、更新がなければ idle とする。Linux は Avalonia の X11 バックエンドを使い、互換性のある EGL/OpenGL コンテキストで合成用テクスチャを共有する。どちらも共有を利用できない場合は、オフスクリーン描画を CPU に読み戻して表示する。`--cpu-viewport` で CPU 転送を指定できる。ビューポートは読み込んだ状態をプレビューし、物理シミュレーションは進めない。

- Explorer の + から選択中の Instance の子を追加する。候補は生成可能な非 Service 型から取得し、型名の大文字・小文字を区別しない部分一致で検索できる。追加後は親を展開して新しい子を選択する。同名の子がある場合は連番を付ける。Application 直下の Workspace は一つに制限する。
- Explorer の Assets から開発用 Assets ディレクトリを閲覧し、ファイルの取り込み、ファイル・フォルダーの作成と名前変更、外部アプリでのファイル表示を行う。選択中の Resource には一覧中のファイルを割り当て、または参照を解除できる。ファイルの名前変更は Resource の参照を自動変更しない。Properties での FilePath 編集時と一覧からの割り当て時にはファイルの存在を確認する。
- Explorer の下に Properties パネルがあり、選択中の Instance の名前とシーンに保存される値を編集できる。ベクトルなどの成分はカンマ区切り、参照は Application 基準のパスで入力する。Save は現在のファイルに書き込み、Save As は保存先を選ぶ。未保存の状態で閉じる・読み直す・別のシーンを開く場合は確認する。

## ギズモ

- Windows の D3D11 共有ビューポートでは、カメラやシーンの変化に伴うギズモの再描画を、3D フレームの共有テクスチャ更新と同じタイミングで要求する。

- Explorer で単一の Spatial を選び、Toolbar の Move / Rotate / Resize と World / Local を選ぶ。Move は正負 6 軸、Rotate は 3 軸のリング、Resize は Size を持つ BaseCube の 6 方向のハンドルを使う。ドラッグ中はカメラのキー操作を止め、Esc・フォーカス喪失・ポインターキャプチャ喪失で元の状態に戻す。
- Move・Rotate・Resize のスナップは独立して設定できる。初期は有効で、それぞれ 1 stud・15 度・1 stud。増分はドラッグ開始時からの差分に適用する。
- Local の拡縮では反対側の面を固定する。回転した BaseCube を World で拡縮するときは反対側の投影境界を固定し、世界軸への投影に応じてローカル寸法を変える。せん断は行わない。

## 現在のデモシーン

`source/Core/Program.cs` は固定床、5 種類の落下 Cube、Character / Root / Humanoid、および影を落とす DirectionalLight を作る。シーンはワールド Z 軸の周りに 45 度回転し、重力、User の上方向、カメラ初期姿勢も同じ回転に合わせる。カメラは Character モードで開始する。このシーン固有の傾斜は `Workspace.Gravity` の既定値を変更するものではない。

## 検証と今後の変更時の確認点

- `dotnet restore` と `dotnet build` でビルドを確認する。既存の `PhysicalProperties` の未使用フィールド警告がある。
- 親子関係・同名拒否・破棄、CFrame の合成順序・逆変換、Folder を挟む座標変換、Model 中心変更時の子のワールド位置を確認する。
- 物理では自由落下の単位、Anchored、階層下のワールド同期、円形・楕円円柱の接触を確認する。楕円凸包は多角形近似であり、すべての寸法・衝突条件の安定性は未保証。
- 描画では複数 Cube のメッシュ共有、親変更後の描画キャッシュ、リサイズ、リソース解放を確認する。
- 操作ではカメラ各モード、任意の `UpVector`、WASD・矢印・Space、ウィンドウのフォーカス喪失を確認する。Source のパス解決、Save As、動的実行、診断、停止と再実行は `dotnet run --project tests/SourceChecks/Recubin.SourceChecks.csproj` で確認する。
