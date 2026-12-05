using Avalonia;
using Recubin;
using Recubin.Editor;
using System.Numerics;

var app = new Recubin.Application();
var screen = new ScreenGui { Name = "Screen", Parent = app };
var frame = new Frame { Name = "Frame", Parent = screen, Position = new(0.1f, 0.1f), Size = new(0.2f, 0.2f) };
var other = new Frame { Name = "Other", Parent = screen, Position = new(0.6f, 0.1f), Size = new(0.2f, 0.2f) };
using var overlay = new GuiOverlay();
overlay.SetScene(app);
overlay.SetTarget(frame);
overlay.Measure(new Size(1000, 500));
overlay.Arrange(new Rect(0, 0, 1000, 500));

Require(overlay.Begin(new Point(160, 120)), "Start move inside frame.");
overlay.UpdateDrag(new Point(355, 120));
Require(Math.Abs(frame.Position.X - 0.3f) < 0.001f, "Move snaps right edge to screen centre.");
overlay.End(false);
Require(overlay.Begin(new Point(500, 150)), "Start resize from right handle.");
overlay.UpdateDrag(new Point(598, 150));
Require(Math.Abs(frame.Size.X - 0.3f) < 0.001f, "Resize snaps right edge to another element.");
overlay.End(false);
var beforeReturn = frame.Position;
Require(overlay.Begin(new Point(350, 120)), "Start move to test return.");
overlay.UpdateDrag(new Point(380, 120));
overlay.UpdateDrag(new Point(350, 120));
overlay.End(false);
Require(frame.Position == beforeReturn, "Returning to drag origin restores position without snapping.");
var original = frame.Position;
Require(overlay.Begin(new Point(350, 120)), "Start second move.");
overlay.UpdateDrag(new Point(400, 160));
overlay.End(true);
Require(frame.Position == original, "Cancel restores position.");
Require(overlay.Hit(new Point(610, 80)) == other, "Hit testing finds visible object.");
Console.WriteLine("GUI editor geometry checks passed.");

static void Require(bool condition, string message) {
    if (!condition) throw new Exception(message);
}