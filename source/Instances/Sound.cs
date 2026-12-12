using Hexa.NET.MiniAudio;
using System.Numerics;

namespace Recubin;

/// <summary>Loads and controls one 2D or spatial audio source.</summary>
public sealed class Sound : Resource {
    private float volume = 1;
    private bool looped;
    // The native graph retains the ma_sound address until SoundUninit completes.
    private readonly MaSound[] native = GC.AllocateArray<MaSound>(1, pinned: true);
    internal ref MaSound Native => ref native[0];
    internal AudioPlayer? Player;
    internal bool Initialized;

    public bool IsPlaying => Initialized && MiniAudio.SoundIsPlaying(in Native) != 0;

    public float Volume {
        get => volume;
        set {
            if (!float.IsFinite(value) || value < 0 || value > 4) throw new ArgumentOutOfRangeException(nameof(value));
            volume = value;
            if (Initialized) MiniAudio.SoundSetVolume(ref Native, volume);
        }
    }

    public bool Looped {
        get => looped;
        set {
            looped = value;
            if (Initialized) MiniAudio.SoundSetLooping(ref Native, value ? 1u : 0u);
        }
    }

    public Sound() => Name = nameof(Sound);

    public void Play() {
        var app = FindApplication();
        if (app?.AudioPlayer is not { } player) throw new InvalidOperationException("Audio is not initialized for this scene.");
        player.Play(this);
    }

    public void Stop() => Player?.Stop(this);

    public override void Destroy() {
        Stop();
        base.Destroy();
    }

    protected override void OnFilePathChanging() {
        Stop();
        base.OnFilePathChanging();
    }

    internal bool TryGetWorldPosition(out Vector3 position) {
        for (Instance? node = Parent; node != null; node = node.Parent) {
            if (node is Spatial spatial) {
                position = spatial.WorldPosition;
                return true;
            }
        }
        position = default;
        return false;
    }

    private Application? FindApplication() {
        for (Instance? node = this; node != null; node = node.Parent) {
            if (node is Application app) return app;
        }
        return null;
    }
}
