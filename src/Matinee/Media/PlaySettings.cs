namespace Matinee.Media;

/// <summary>Settings for playing a video file or URL as the stream (the <c>play_*</c> directives).</summary>
public sealed record PlaySettings
{
    /// <summary>Accept play requests (from the admin API, or from an uplinked cloud instance).</summary>
    public bool Enabled { get; init; }
    public string Ffmpeg { get; init; } = "ffmpeg";
    /// <summary>Local files may be played from under this directory. Null: http(s) URLs only.</summary>
    public string? Root { get; init; }
    public AdaptEncoder Encoder { get; init; } = AdaptEncoder.X264;
    public string VaapiDevice { get; init; } = "/dev/dri/renderD128";
    /// <summary>Video bitrate of the re-encode (kbit/s).</summary>
    public int Kbps { get; init; } = 5000;
    /// <summary>Largest picture height; taller sources are scaled down.</summary>
    public int Height { get; init; } = 1080;
    public string Preset { get; init; } = "veryfast";
    public int AudioKbps { get; init; } = 160;
    public string[] ExtraArgs { get; init; } = [];

    public bool Equals(PlaySettings? o) => o is not null && Enabled == o.Enabled && Ffmpeg == o.Ffmpeg && Root == o.Root &&
        Encoder == o.Encoder && VaapiDevice == o.VaapiDevice && Kbps == o.Kbps && Height == o.Height &&
        Preset == o.Preset && AudioKbps == o.AudioKbps && ExtraArgs.AsSpan().SequenceEqual(o.ExtraArgs);

    public override int GetHashCode() => HashCode.Combine(Enabled, Ffmpeg, Root, Kbps, Height);
}
