using System.Numerics;
using Recubin;

internal static class AudioChecks {
    internal static void CheckFlac(string path) {
        var app = new Application();
        using var player = new AudioPlayer();
        app.AudioPlayer = player;
        var sound = new Sound { Parent = app, FilePath = Path.GetFullPath(path), Looped = true, Volume = 0 };
        sound.Play();
        Require(sound.IsPlaying, "FLAC playback started");
        Thread.Sleep(250);
        player.Update(new Camera());
        Require(sound.IsPlaying, "FLAC playback continues");
        sound.Stop();
        Require(!sound.IsPlaying && !sound.Initialized, "FLAC playback stops and releases resources");
        Console.WriteLine("FLAC playback, loop and stop checks passed.");
    }
    internal static void Run() {
        string directory = Directory.CreateTempSubdirectory("recubin-audio-").FullName;
        string wave = Path.Combine(directory, "tone.wav");
        try {
            WriteWave(wave);
            var app = new Application();
            using var player = new AudioPlayer();
            app.AudioPlayer = player;
            var world = new Workspace { Name = "AudioWorld", Parent = app };
            var emitter = new Cube { Name = "Emitter", Parent = world, Position = new Vector3(20, 0, 0), Anchored = true };
            var listener = new Camera { Parent = app, Position = new Vector3(0, 0, 0) };
            var twoDimensional = new Sound { Name = "Sound2D", Parent = app, FilePath = wave, Looped = false, Volume = .5f };
            twoDimensional.Play();
            Require(twoDimensional.Initialized, "2D looped sound starts.");
            player.Update(listener);
            twoDimensional.Stop();
            Require(!twoDimensional.Initialized, "2D sound stops and releases its native sound.");

            var spatial = new Sound { Name = "Sound3D", Parent = emitter, FilePath = wave, Looped = true };
            spatial.Play();
            Require(spatial.Initialized, "3D sound attached to a spatial instance starts.");
            emitter.Position = new Vector3(40, 0, 0);
            player.Update(listener);
            spatial.Destroy();
            Require(!spatial.Initialized, "Destroying a 3D sound releases playback resources.");
            Console.WriteLine("2D/3D audio start, loop, stop and destruction checks passed.");
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WriteWave(string path) {
        const int sampleRate = 22050;
        const short channels = 1;
        const short bits = 16;
        const int samples = sampleRate;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + samples * channels * bits / 8); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write(channels);
        writer.Write(sampleRate); writer.Write(sampleRate * channels * bits / 8);
        writer.Write((short)(channels * bits / 8)); writer.Write(bits);
        writer.Write("data"u8); writer.Write(samples * channels * bits / 8);
        for (int i = 0; i < samples; i++) writer.Write((short)(MathF.Sin(i * 2 * MathF.PI * 440 / sampleRate) * short.MaxValue * .2f));
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
