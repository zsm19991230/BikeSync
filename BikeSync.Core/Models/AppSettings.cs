using System.Text.Json.Serialization;

namespace BikeSync.Core.Models;

public sealed class AppSettings
{
    public string DownloadDirectory { get; set; } = string.Empty;
    public bool SaveActivityCopies { get; set; } = true;
    public string Theme { get; set; } = "ember";
    public string IntervalsCalendarUrl { get; set; } = string.Empty;
    public StravaAppSettings Strava { get; set; } = new();
    public RidingHudSettings RidingHud { get; set; } = new();
    public DouyinOverlaySettings DouyinOverlay { get; set; } = new();

    public static AppSettings CreateDefault(string defaultDownloadDirectory) => new()
    {
        DownloadDirectory = defaultDownloadDirectory,
        SaveActivityCopies = true,
        Theme = "ember",
        IntervalsCalendarUrl = string.Empty,
        Strava = new StravaAppSettings(),
        RidingHud = new RidingHudSettings(),
        DouyinOverlay = new DouyinOverlaySettings(),
    };
}

/// <summary>Window position, size and pin state of the always-on-top Douyin overlay.</summary>
public sealed class DouyinOverlaySettings
{
    public int Left { get; set; } = int.MinValue;
    public int Top { get; set; } = int.MinValue;
    public int Width { get; set; } = 460;
    public int Height { get; set; } = 820;

    /// <summary>Keeps the Douyin window above MyWhoosh and other apps.</summary>
    public bool Topmost { get; set; } = true;
}

/// <summary>
/// Configuration for the always-on-top windows that mirror crops of the
/// MyWhoosh window while another app (for example Douyin) covers it.
/// </summary>
public sealed class RidingHudSettings
{
    public bool Enabled { get; set; }
    public string TargetProcess { get; set; } = string.Empty;

    /// <summary>Each entry produces its own floating mirror window.</summary>
    public List<RidingHudRegionSettings> Regions { get; set; } = new();

    /// <summary>
    /// True while the game window is parked outside the desktop so the overlays
    /// can keep showing live frames without the game covering other apps.
    /// </summary>
    public bool GameHidden { get; set; }

    public int GameLeft { get; set; }
    public int GameTop { get; set; }
    public int GameWidth { get; set; }
    public int GameHeight { get; set; }

    // Older settings files stored a single region directly on this object.
    // These properties are only read for migration and are never written back.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SourceX { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SourceY { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SourceWidth { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SourceHeight { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowLeft { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowTop { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowWidth { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowHeight { get; set; }

    public bool HasRegion => Regions.Count > 0;

    /// <summary>Moves a legacy single region into the list, then clears it.</summary>
    public void Normalize()
    {
        Regions ??= new List<RidingHudRegionSettings>();
        if (Regions.Count == 0 && SourceWidth > 0 && SourceHeight > 0)
        {
            Regions.Add(new RidingHudRegionSettings
            {
                SourceX = SourceX,
                SourceY = SourceY,
                SourceWidth = SourceWidth,
                SourceHeight = SourceHeight,
                WindowLeft = WindowLeft,
                WindowTop = WindowTop,
                WindowWidth = WindowWidth,
                WindowHeight = WindowHeight,
            });
        }

        SourceX = 0;
        SourceY = 0;
        SourceWidth = 0;
        SourceHeight = 0;
        WindowLeft = 0;
        WindowTop = 0;
        WindowWidth = 0;
        WindowHeight = 0;
    }

    public RidingHudSettings Clone()
    {
        var clone = (RidingHudSettings)MemberwiseClone();
        clone.Regions = Regions.Select(region => region.Clone()).ToList();
        return clone;
    }
}

public sealed class RidingHudRegionSettings
{
    public int SourceX { get; set; }
    public int SourceY { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int WindowLeft { get; set; } = int.MinValue;
    public int WindowTop { get; set; } = int.MinValue;
    public int WindowWidth { get; set; } = 420;
    public int WindowHeight { get; set; } = 236;

    public RidingHudRegionSettings Clone() =>
        (RidingHudRegionSettings)MemberwiseClone();
}

public sealed class StravaAppSettings
{
    public const string DefaultRedirectUri = "http://127.0.0.1:53682/callback";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string RedirectUri { get; set; } = DefaultRedirectUri;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}
