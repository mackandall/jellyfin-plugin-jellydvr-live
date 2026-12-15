using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DvrLive.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public const string ModeOff = "off";
    public const string ModeOnDemand = "on-demand";
    public const string ModeFromTuneIn = "from-tune-in";

    public const string RelayManifests = "manifests";
    public const string RelayAll = "all";
    public const string RelayOff = "off";

    /// <summary>
    /// "from-tune-in": buffer every channel someone watches, from the moment they tune in.
    /// "on-demand": only when a viewer asks for it (Start buffer). "off": never.
    /// </summary>
    public string Mode { get; set; } = ModeFromTuneIn;

    /// <summary>Start buffering only once a viewer has stayed on a channel this long (seconds), so surfing starts nothing.</summary>
    public int StartAfterSeconds { get; set; } = 30;

    /// <summary>Stop buffering this long after the last viewer stopped or changed channel (minutes).</summary>
    public int StopAfterLeavingMinutes { get; set; } = 1;

    /// <summary>
    /// Keep buffering this long after the last viewer's app went silent without stopping (minutes),
    /// in case it comes back (network drop, app crash, TV switched off).
    /// </summary>
    public int KeepBufferingMinutes { get; set; } = 10;

    /// <summary>
    /// How many tuner inputs can actually stream at once (0 = use Jellyfin's tuner count). When
    /// they are all in use, buffers on channels nobody is watching stop at once, so a new channel
    /// or a scheduled recording can open.
    /// </summary>
    public int TunerInputs { get; set; }

    /// <summary>Delete a buffer nobody kept this long after its last viewer left (hours).</summary>
    public int DeleteAfterHours { get; set; } = 4;

    /// <summary>Library tag put on buffer recordings until they're kept (other plugins key off it).</summary>
    public string BufferTag { get; set; } = "Live buffer";

    /// <summary>Server Multiview: the server combines several channels into one picture for TVs that can't play several.</summary>
    public bool MultiviewEnabled { get; set; } = true;

    /// <summary>How many server Multiviews may run at once (each one keeps the GPU busy).</summary>
    public int MultiviewMax { get; set; } = 1;

    /// <summary>The GPU's render device (/dev/dri/renderD129); empty = the first that passes the test.</summary>
    public string MultiviewDevice { get; set; } = string.Empty;

    /// <summary>The ffmpeg to use; empty = Jellyfin's own.</summary>
    public string MultiviewFfmpeg { get; set; } = string.Empty;

    /// <summary>The combined picture's bit rate (Mb/s).</summary>
    public int MultiviewBitrateMbps { get; set; } = 10;

    /// <summary>
    /// Channel relay for M3U tuners: HLS channels are turned into one steady MPEG-TS stream (best
    /// quality level, fixed layout, no clock jumps at ads) before Jellyfin's ffmpeg reads them.
    /// "manifests": channels whose address is a playlist (.m3u8/.m3u). "all": also addresses without an
    /// extension (proxies), passed through untouched when they aren't a playlist. "off": never.
    /// </summary>
    public string RelayMode { get; set; } = RelayManifests;
}
