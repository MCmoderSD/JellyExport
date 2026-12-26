using Jellyfin.Plugin.JellyExport.Configuration;

namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>The supported Intel Quick Sync encoders.</summary>
public sealed record VideoEncoder(string Id, string Label, bool TenBit)
{
    public static readonly VideoEncoder Av1 = new("av1_qsv", "AV1", true);
    public static readonly VideoEncoder Hevc = new("hevc_qsv", "HEVC (H.265)", true);
    public static readonly VideoEncoder H264 = new("h264_qsv", "AVC (H.264)", false);

    /// <summary>Gets all encoders, preferred first.</summary>
    public static IReadOnlyList<VideoEncoder> All { get; } = [Av1, Hevc, H264];

    /// <summary>Gets the pixel format handed to the encoder.</summary>
    public string PixelFormat => TenBit ? "p010le" : "nv12";

    public static VideoEncoder? Find(string? id) => All.FirstOrDefault(e => e.Id == id);

    public EncoderSettings Settings(PluginConfiguration configuration) =>
        this == Av1 ? configuration.Av1 : this == Hevc ? configuration.Hevc : configuration.H264;
}
