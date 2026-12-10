# Recubin-2
The C# game engine inspired by Roblox, successor of the Recubin

## 再生時の時間スケール

```powershell
dotnet run -- examples/terrain/DamBreak.rcbn --time-scale 4
dotnet run -- examples/terrain/DamBreak.rcbn --time-scale 4 --skip-water
```

`--time-scale` の既定値は 1 です。4 を指定すると、処理が追いつく範囲で Source、キャラクター入力、物理、水を含むシミュレーション時間が実時間の約 4 倍で進みます。描画と Watchman の Heartbeat は実時間に従います。描画は平均 60 Hz が上限です。`Application.Sleep(0)` は次の更新で再開し、正の秒数を指定した待機はシミュレーション時間で計測します。物理は固定 60 刻み/シミュレーション秒で進み、メインループは最大 8 刻みまでまとめて処理します。

`--skip-water` を指定すると、水の未処理セル訪問が合計 2,048 件に達したときに描画を毎秒 1 回に抑え、空いた時間を水の計算に使います。活動中の水セルがなくなると通常の描画に戻ります。Space で決壊させるダムなど、流動途中の描画を省いて結果を確認したいときに使えます。入力、物理、水の更新周期は通常どおりです。


## ゲーム内 GUI サンプル

~~~powershell
dotnet run -- examples/gui/GuiDemo.rcbn
dotnet run --project editor/Recubin.Editor.csproj -- examples/gui/GuiDemo.rcbn
~~~

ボタンをクリックするとカウンターが変わります。エディターでは GUI を選択し、ビューポートで移動・リサイズできます。位置とサイズは親要素に対する比率です。
