using Hexa.NET.MiniAudio;
using System.Numerics;

namespace Recubin;

internal sealed class AudioPlayer : IDisposable {
    private enum DiagnosticStage { Mock, Init, Listener, Real }

    // miniaudio retains pointers into ma_engine while its device thread is alive.
    // Keep the native struct in the pinned object heap until EngineUninit returns.
    private readonly MaEngine[] engine = GC.AllocateArray<MaEngine>(1, pinned: true);
    private readonly HashSet<Sound> active = new();
    private bool initialized;
    private readonly DiagnosticStage diagnosticStage = ReadDiagnosticStage();
    private bool mocked => diagnosticStage == DiagnosticStage.Mock;

    private static DiagnosticStage ReadDiagnosticStage() {
        string? value = Environment.GetEnvironmentVariable("RECUBIN_AUDIO_STAGE");
        if (string.IsNullOrWhiteSpace(value)) return DiagnosticStage.Real;
        if (Enum.TryParse(value,ignoreCase:true,out DiagnosticStage stage)) return stage;
        throw new InvalidOperationException($"Unknown RECUBIN_AUDIO_STAGE '{value}'. Use Mock, Init, Listener, or Real.");
    }

    internal AudioPlayer() {
        Console.WriteLine($"Audio diagnostic stage: {diagnosticStage}");
        if (mocked) return;
        Console.WriteLine("MiniAudio EngineInit: begin");
        MaEngineConfig config = MiniAudio.EngineConfigInit();
        MaResult result = MiniAudio.EngineInit(in config, ref engine[0]);
        Console.WriteLine($"MiniAudio EngineInit: returned {result}");
        if (result != MaResult.Success) throw new InvalidOperationException($"Could not initialize audio: {result}.");
        initialized = true;
    }

    internal void Play(Sound sound) {
        ArgumentNullException.ThrowIfNull(sound);
        if (mocked) {
            Stop(sound);
            sound.Player = this;
            return;
        }
        if (sound.FilePath.Length == 0 || !File.Exists(sound.FilePath)) {
            throw new FileNotFoundException("Assign a valid Sound.FilePath before playback.", sound.FilePath);
        }
        Stop(sound);
        uint flags = (uint)(sound.Looped ? MaSoundFlags.FlagLooping : 0);
        bool spatial = sound.TryGetWorldPosition(out Vector3 position);
        if (!spatial) flags |= (uint)MaSoundFlags.FlagNoSpatialization;
        MaResult result = OperatingSystem.IsWindows()
            ? MiniAudio.SoundInitFromFileW(ref engine[0], sound.FilePath, flags, default, default, ref sound.Native)
            : MiniAudio.SoundInitFromFile(ref engine[0], sound.FilePath, flags, default, default, ref sound.Native);
        if (result != MaResult.Success) throw new InvalidOperationException($"Could not load sound '{sound.FilePath}': {result}.");
        sound.Initialized = true;
        sound.Player = this;
        MiniAudio.SoundSetVolume(ref sound.Native, sound.Volume);
        if (spatial) SetPosition(sound, position);
        result = MiniAudio.SoundStart(ref sound.Native);
        if (result != MaResult.Success) {
            Release(sound);
            throw new InvalidOperationException($"Could not play sound '{sound.FilePath}': {result}.");
        }
        active.Add(sound);
    }

    internal void Stop(Sound sound) {
        if (sound.Player != this) return;
        if (sound.Initialized) Release(sound);
        active.Remove(sound);
    }

    internal void Update(Camera? camera) {
        if (!initialized) return;
        if (diagnosticStage == DiagnosticStage.Init) return;
        if (camera != null) {
            Vector3 position = camera.WorldPosition / 20f;
            Vector3 direction = camera.Direction;
            MiniAudio.EngineListenerSetPosition(ref engine[0], 0, position.X, position.Y, position.Z);
            MiniAudio.EngineListenerSetDirection(ref engine[0], 0, direction.X, direction.Y, direction.Z);
        }
        foreach (Sound sound in active.ToArray()) {
            if (!sound.Initialized || sound.Parent == null) {
                Stop(sound);
                continue;
            }
            if (sound.TryGetWorldPosition(out Vector3 position)) SetPosition(sound, position);
            if (!sound.Looped && MiniAudio.SoundIsPlaying(in sound.Native) == 0) Stop(sound);
        }
    }

    private void SetPosition(Sound sound, Vector3 position) {
        position /= 20f;
        MiniAudio.SoundSetPosition(ref sound.Native, position.X, position.Y, position.Z);
    }

    private static void Release(Sound sound) {
        MiniAudio.SoundStop(ref sound.Native);
        MiniAudio.SoundUninit(ref sound.Native);
        sound.Initialized = false;
        sound.Player = null;
    }

    public void Dispose() {
        foreach (Sound sound in active.ToArray()) Stop(sound);
        if (initialized) {
            MiniAudio.EngineUninit(ref engine[0]);
            initialized = false;
        }
    }
}
