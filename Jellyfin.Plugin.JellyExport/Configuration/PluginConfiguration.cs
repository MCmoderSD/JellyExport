using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyExport.Configuration;

/// <summary>Quality limits of one encoder. CQ is ffmpeg's -global_quality (1-51, lower is better and larger).</summary>
public class EncoderSettings
{
    public bool Enabled { get; set; } = true;

    public int MinQuality { get; set; } = 20;

    public int MaxQuality { get; set; } = 40;

    public int DefaultQuality { get; set; } = 24;
}

public class PluginConfiguration : BasePluginConfiguration
{
    public EncoderSettings Av1 { get; set; } = new();

    public EncoderSettings Hevc { get; set; } = new();

    public EncoderSettings H264 { get; set; } = new();

    // 0 switches a limit off, except for the retention time; storage keeps a cap of its own.

    public int MaxConcurrentJobs { get; set; } = 1;

    /// <summary>Gets or sets the number of exports one user may have queued or running.</summary>
    public int MaxJobsPerUser { get; set; }

    /// <summary>Gets or sets how long finished files are kept, from 1 to 720 hours.</summary>
    public double RetentionHours { get; set; } = 24;

    public double StorageLimitGb { get; set; } = 120;
}
