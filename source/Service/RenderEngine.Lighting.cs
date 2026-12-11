using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using System.Numerics;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private const ushort SceneView = 48;
    private const int MaxLights = 8;
    internal const int MaxNeonLights = 8;
    private const int MaxShadowFaces = MaxLights * 6;
    private const float ShadowNear = 0.1f;
    private static readonly Lighting DefaultLighting = new();
    private static readonly Vector3[] PointFaces = [
        Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ
    ];

    private Lighting? lighting;
    private readonly List<Spatial> lightNodes = new();
    private readonly List<Planet> planets = new();
    private readonly record struct SceneLight(Vector3 Position, Vector3 Direction, LightSource Source, float Range, float Cone, int Kind);
    private readonly SceneLight[] activeLights = new SceneLight[MaxLights];
    private readonly Vector4[] lightData = new Vector4[MaxLights * 4];
    private readonly Vector4[] neonLightData = new Vector4[MaxNeonLights * 2];
    internal int NeonLightCount { get; private set; }
    private readonly Matrix4x4[] shadowMatrices = new Matrix4x4[MaxShadowFaces];
    private UniformHandle ambientUniform, lightsUniform, shadowMatricesUniform, shadowInfoUniform, shadowTexelUniform, shadowSampler;
    private UniformHandle neonLightsUniform, neonInfoUniform, emissionUniform;
    private ProgramHandle shadowProgram = new(ushort.MaxValue);
    private FrameBufferHandle shadowTarget = new(ushort.MaxValue);
    private TextureHandle shadowColor;
    private Vector4 ambient, shadowInfo;
    private int atlasColumns, atlasRows, shadowResolution;

    private void InitializeLighting(string backend) {
        shadowProgram = Graphics.CreateProgram(LoadShader(backend, "vs_shadow.bin"), LoadShader(backend, "fs_shadow.bin"), true);
        if (!shadowProgram.Valid) throw new InvalidOperationException("Could not create the shadow shader program.");
        ambientUniform = Graphics.CreateUniform("u_ambient", UniformType.Vec4, 1);
        lightsUniform = Graphics.CreateUniform("u_lights", UniformType.Vec4, MaxLights * 4);
        neonLightsUniform = Graphics.CreateUniform("u_neonLights", UniformType.Vec4, MaxNeonLights * 2);
        neonInfoUniform = Graphics.CreateUniform("u_neonInfo", UniformType.Vec4, 1);
        emissionUniform = Graphics.CreateUniform("u_emission", UniformType.Vec4, 1);
        shadowMatricesUniform = Graphics.CreateUniform("u_shadowMatrices", UniformType.Mat4, MaxShadowFaces);
        shadowInfoUniform = Graphics.CreateUniform("u_shadowInfo", UniformType.Vec4, 1);
        shadowTexelUniform = Graphics.CreateUniform("u_shadowTexel", UniformType.Vec4, 1);
        shadowSampler = Graphics.CreateUniform("s_shadow", UniformType.Sampler, 1);
    }

    private void ReleaseLighting() {
        if (shadowTarget.Valid) {
            Graphics.DestroyFrameBuffer(shadowTarget);
            shadowTarget = new(ushort.MaxValue);
        }
        if (!shadowProgram.Valid) return;
        Graphics.DestroyProgram(shadowProgram);
        shadowProgram = new(ushort.MaxValue);
        Graphics.DestroyUniform(ambientUniform);
        Graphics.DestroyUniform(lightsUniform);
        Graphics.DestroyUniform(neonLightsUniform);
        Graphics.DestroyUniform(neonInfoUniform);
        Graphics.DestroyUniform(emissionUniform);
        Graphics.DestroyUniform(shadowMatricesUniform);
        Graphics.DestroyUniform(shadowInfoUniform);
        Graphics.DestroyUniform(shadowTexelUniform);
        Graphics.DestroyUniform(shadowSampler);
    }

    private void PrepareLighting() {
        PrepareNeonLights();
        Lighting settings = lighting ?? DefaultLighting;
        int count = 0;
        int faceCount = 0;
        bool shadows = settings.ShadowsEnabled && float.IsFinite(settings.ShadowDistance) && settings.ShadowDistance > ShadowNear;
        foreach (Spatial node in lightNodes) {
            SceneLight light = node switch {
                PointLight point => new(point.WorldPosition, default, point.Source, point.Range, 0, 0),
                SpotLight spot => new(spot.WorldPosition, spot.WorldDirection, spot.Source, spot.Range,
                    Math.Clamp(spot.ConeAngle, 1f, 179f) * (MathF.PI / 180f), 1),
                DirectionalLight sun => new(default, sun.WorldDirection, sun.Source, 0, 0, 2),
                Planet planet => new(default, -planet.SkyDirection, planet.Source, 0, 0, 2),
                _ => throw new InvalidOperationException("Unexpected light node.")
            };
            if (!light.Source.Enabled || !float.IsFinite(light.Source.Brightness) || light.Source.Brightness <= 0 ||
                (light.Kind != 2 && (!float.IsFinite(light.Range) || light.Range <= 0)) ||
                !float.IsFinite(light.Cone)) continue;
            int slot = count * 4;
            int firstFace = -1;
            if (shadows && light.Source.CastShadows && (light.Kind == 2 || light.Range > ShadowNear)) {
                firstFace = faceCount;
                faceCount += light.Kind == 0 ? 6 : 1;
            }
            activeLights[count++] = light;
            lightData[slot] = new(light.Position, light.Range);
            lightData[slot + 1] = new(light.Direction, light.Kind);
            var color = light.Source.Color;
            lightData[slot + 2] = new(color.R, color.G, color.B, light.Source.Brightness);
            lightData[slot + 3] = new(MathF.Cos(light.Cone * 0.5f), firstFace, 0, 0);
            if (count == MaxLights) break;
        }

        var ambientColor = settings.AmbientColor;
        ambient = new(ambientColor.R * settings.AmbientBrightness, ambientColor.G * settings.AmbientBrightness,
            ambientColor.B * settings.AmbientBrightness, count);
        if (faceCount == 0) return;
        EnsureShadowTarget(faceCount, settings.ShadowMapResolution);
        shadowInfo = new(atlasColumns, atlasRows, Math.Max(0, settings.ShadowBias),
            Graphics.GetCaps()->OriginBottomLeft != 0 ? -settings.ShadowDistance : settings.ShadowDistance);

        for (int i = 0; i < count; i++) {
            int firstFace = (int)lightData[i * 4 + 3].Y;
            if (firstFace < 0) continue;
            SceneLight light = activeLights[i];
            // World-space texel size for orthographic maps and texel size per unit of depth for perspective maps.
            lightData[i * 4 + 3].Z = (light.Kind switch {
                0 => 2f,
                1 => 2f * MathF.Tan(light.Cone * 0.5f),
                _ => 2f * settings.ShadowDistance
            }) / shadowResolution;
            switch (light.Kind) {
                case 0:
                    for (int face = 0; face < PointFaces.Length; face++) {
                        DrawShadow(firstFace + face, light.Position, PointFaces[face],
                            Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1, ShadowNear, light.Range));
                    }
                    break;
                case 1:
                    DrawShadow(firstFace, light.Position, light.Direction,
                        Matrix4x4.CreatePerspectiveFieldOfView(light.Cone, 1, ShadowNear, light.Range));
                    break;
                case 2:
                    float distance = settings.ShadowDistance;
                    DrawShadow(firstFace, Camera.WorldPosition - light.Direction * distance * 2, light.Direction,
                        Matrix4x4.CreateOrthographic(distance * 2, distance * 2, ShadowNear, distance * 4));
                    break;
            }
        }
    }

    private void PrepareNeonLights() {
        NeonLightCount = 0;
        var viewProjection = Camera.View * Camera.Projection;
        var eye = Camera.WorldPosition;
        Span<float> scores = stackalloc float[MaxNeonLights];
        foreach (var draw in shadowTerrain) {
            float scale = draw.Transform.M11;
            foreach (var emitter in draw.Mesh.Emitters) {
                // Move the representative point slightly into the empty space so it can light coplanar receivers.
                Vector3 position = Vector3.Transform(emitter.Center + emitter.Normal * 0.5f, draw.Transform);
                Consider(position, emitter.Color, emitter.Area * scale * scale, 1f, scores);
            }
        }
        foreach (var cube in cubes) {
            if (cube.Material != Material.Neon || cube.Transparency >= 1f) continue;
            Vector3 size = Vector3.Abs(cube.Size);
            float area = 2f * (size.X * size.Y + size.Y * size.Z + size.Z * size.X);
            var color = cube.Color;
            Consider(cube.WorldPosition, new(color.R, color.G, color.B), area, 1f - cube.Transparency, scores);
        }

        void Consider(Vector3 position, Vector3 color, float area, float opacity, Span<float> ranking) {
            if (!float.IsFinite(area) || area <= 0 || !float.IsFinite(opacity)) return;
            float size = MathF.Pow(area / 6f, 0.25f);
            float range = Math.Clamp(10f * size, 4f, 20f);
            float brightness = Math.Clamp(size, 0.35f, 2f) * opacity;
            float distanceSquared = Vector3.DistanceSquared(position, eye);
            float luminance = Vector3.Dot(color, new(0.2126f, 0.7152f, 0.0722f));
            float score = luminance * brightness / (1f + distanceSquared / (range * range));
            if (!float.IsFinite(score) || score <= 0 ||
                (NeonLightCount == MaxNeonLights && score <= ranking[^1])) return;
            var bounds = new Vector3(range);
            if (!InFrustum(position - bounds, position + bounds, viewProjection)) return;

            int index = Math.Min(NeonLightCount, MaxNeonLights - 1);
            while (index > 0 && score > ranking[index - 1]) {
                ranking[index] = ranking[index - 1];
                neonLightData[index * 2] = neonLightData[index * 2 - 2];
                neonLightData[index * 2 + 1] = neonLightData[index * 2 - 1];
                index--;
            }
            ranking[index] = score;
            neonLightData[index * 2] = new(position, range);
            neonLightData[index * 2 + 1] = new(color, brightness);
            NeonLightCount = Math.Min(NeonLightCount + 1, MaxNeonLights);
        }
    }

    private void BindEmission(float strength) {
        var value = new Vector4(strength, 0, 0, 0);
        Graphics.SetUniform(emissionUniform, &value, 1);
    }

    private void EnsureShadowTarget(int faces, int requestedResolution) {
        int columns = (int)Math.Ceiling(Math.Sqrt(faces));
        int rows = (faces + columns - 1) / columns;
        int maximum = Math.Min((int)Graphics.GetCaps()->limits.MaxTextureSize, 4096) / columns;
        int resolution = Math.Clamp(requestedResolution, 16, Math.Min(maximum, 2048));
        if (shadowTarget.Valid && atlasColumns == columns && atlasRows == rows && shadowResolution == resolution) return;
        if (shadowTarget.Valid) Graphics.DestroyFrameBuffer(shadowTarget);
        atlasColumns = columns;
        atlasRows = rows;
        shadowResolution = resolution;
        ushort width = (ushort)(columns * resolution);
        ushort height = (ushort)(rows * resolution);
        var attachments = stackalloc TextureHandle[2];
        attachments[0] = Graphics.CreateTexture2d(width, height, false, 1, TextureFormat.R32F,
            (ulong)TextureFlags.Rt, null, 0);
        attachments[1] = Graphics.CreateTexture2d(width, height, false, 1, TextureFormat.D24S8,
            (ulong)TextureFlags.RtWriteOnly, null, 0);
        shadowTarget = attachments[0].Valid && attachments[1].Valid
            ? Graphics.CreateFrameBufferFromHandles(2, attachments, true)
            : new(ushort.MaxValue);
        if (!shadowTarget.Valid) {
            if (attachments[0].Valid) Graphics.DestroyTexture(attachments[0]);
            if (attachments[1].Valid) Graphics.DestroyTexture(attachments[1]);
            throw new InvalidOperationException("Could not create the shadow atlas.");
        }
        shadowColor = attachments[0];
    }

    private void DrawShadow(int index, Vector3 position, Vector3 direction, Matrix4x4 projection) {
        Vector3 up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        Matrix4x4 view = Matrix4x4.CreateLookTo(position, direction, up);
        // Keep [0, 1] depth for sampling, including on OpenGL.
        shadowMatrices[index] = view * projection;
        AdjustClipDepth(ref projection);
        ushort viewId = (ushort)index;
        int row = index / atlasColumns;
        Graphics.SetViewFrameBuffer(viewId, shadowTarget);
        Graphics.SetViewRect(viewId, (short)(index % atlasColumns * shadowResolution),
            (short)(row * shadowResolution), (ushort)shadowResolution, (ushort)shadowResolution, 0f, 1f);
        Graphics.SetViewClear(viewId, (ushort)(ClearFlags.Color | ClearFlags.Depth), 0xffffffff, 1f, 0);
        Graphics.SetViewTransform(viewId, &view, &projection);
        Graphics.Touch(viewId);
        foreach (Cube cube in cubes) {
            if (cube.Transparency != 0) continue;
            BindMesh(cube.Shape, CubeTransform(cube));
            Graphics.SetState((ulong)(StateFlags.WriteRgb | StateFlags.WriteZ | StateFlags.DepthTestLess | StateFlags.CullCw), 0);
            Graphics.Submit(viewId, shadowProgram, 0, 255);
        }
        DrawTerrainShadows(viewId, shadowMatrices[index]);
    }

    private void BindLighting() {
        var neonInfo = new Vector4(NeonLightCount, 0, 0, 0);
        Graphics.SetUniform(neonInfoUniform, &neonInfo, 1);
        if (NeonLightCount > 0) {
            fixed (Vector4* values = neonLightData) {
                Graphics.SetUniform(neonLightsUniform, values, MaxNeonLights * 2);
            }
        }
        Vector4 texel = shadowTarget.Valid
            ? new(1f / (atlasColumns * shadowResolution), 1f / (atlasRows * shadowResolution), 0, 0)
            : Vector4.Zero;
        fixed (Vector4* values = lightData, sceneAmbient = &ambient, info = &shadowInfo) {
            Graphics.SetUniform(ambientUniform, sceneAmbient, 1);
            Graphics.SetUniform(lightsUniform, values, MaxLights * 4);
            Graphics.SetUniform(shadowInfoUniform, info, 1);
        }
        Graphics.SetUniform(shadowTexelUniform, &texel, 1);
        fixed (Matrix4x4* matrices = shadowMatrices) {
            Graphics.SetUniform(shadowMatricesUniform, matrices, MaxShadowFaces);
        }
        if (shadowTarget.Valid) {
            Graphics.SetTexture(0, shadowSampler, shadowColor,
                (uint)(SamplerFlags.MinPoint | SamplerFlags.MagPoint | SamplerFlags.UClamp | SamplerFlags.VClamp));
        }
    }

    private void DrawPlanets() {
        foreach (Planet planet in planets) {
            if (!float.IsFinite(planet.AngularDiameter) || planet.AngularDiameter <= 0) continue;
            const float distance = 50f;
            float diameter = 2f * distance * MathF.Sin(Math.Min(planet.AngularDiameter, 90f) * (MathF.PI / 360f));
            Vector3 center = Camera.WorldPosition + planet.SkyDirection * distance;
            BindMesh(Cube.CubeType.Ball, Matrix4x4.CreateScale(diameter) * Matrix4x4.CreateTranslation(center));
            var color = new Color4(planet.Color.R, planet.Color.G, planet.Color.B, -1f);
            Graphics.SetUniform(colorUniform, &color, 1);
            Graphics.SetState((ulong)(StateFlags.WriteRgb | StateFlags.CullCw | StateFlags.Msaa), 0);
            Graphics.Submit(SceneView, program, 0, 255);
        }
    }
}
