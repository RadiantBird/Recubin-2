# Recubin-2
The C# game engine inspired by Roblox, successor of the Recubin

## 再生時の更新頻度

```powershell
dotnet run -- examples/terrain/DamBreak.rcbn --hz 240
```

`--hz` の既定値は 60 です。240 Hz では、処理が追いつく場合にシミュレーションが実時間の約 4 倍で進みます。描画は平均 60 Hz が上限です。`Application.Sleep(0)` は次の更新で再開し、正の秒数を指定した待機は実時間で計測します。
