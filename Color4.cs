using System.Runtime.InteropServices;

namespace Recubin;

[StructLayout(LayoutKind.Sequential)]
public readonly struct Color4 {
    public readonly float R;
    public readonly float G;
    public readonly float B;
    public readonly float A;

    public Color4(float r, float g, float b, float a) {
        R = r;
        G = g;
        B = b;
        A = a;
    }
}
