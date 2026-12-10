# 物理衝突テスト

リポジトリのルートから実行します。

```powershell
dotnet run -- examples/physics/CollisionTest.rcbn
```

Terrain の丘に置いた楔形ランプと、離れた場所に置いた BaseCube の楔形ランプを並べています。それぞれに Metal のボールと PlasticBrick の箱があり、坂を下って Terrain または固定した BaseCube に当たります。ボールの転がり、箱の滑り、接触後の跳ね返りや停止を比較できます。

シミュレーションを速める場合は `--time-scale 2` などを付けてください。WASD とマウスでカメラを動かせます。
