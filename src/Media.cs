using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media;
using Windows.Media.Control;

namespace VelvetCast;

internal sealed record NowPlaying(string Title, string Artist, string Source, bool Video, double Position,
    double Duration, double Rate, string? Artwork = null, BitmapImage? LocalArtwork = null);

internal sealed record BrowserMedia(string? Title, string? Artist, string? Source, string? Artwork,
    bool Video, double Position, double Duration, double Rate, bool Focused);
internal sealed record BrowserMessage(string? Id, BrowserMedia? Media);

internal sealed class BrowserMediaStore
{
    private sealed record Snapshot(BrowserMedia Media, DateTimeOffset Updated, DateTimeOffset Started);
    private readonly ConcurrentDictionary<string, Snapshot> sessions = new();

    public void Update(BrowserMessage message)
    {
        if (message.Id is not { Length: > 0 and <= 100 } id) return;
        var now = DateTimeOffset.UtcNow;
        if (message.Media is not { Title.Length: > 0, Rate: > 0 and <= 16 } media)
        {
            sessions.TryRemove(id, out _);
            return;
        }
        if (sessions.Count >= 256 && !sessions.ContainsKey(id)) return;
        sessions.AddOrUpdate(id, _ => new(media, now, now),
            (_, old) => new(media, now, old.Media.Title == media.Title ? old.Started : now));
    }

    public NowPlaying? Get()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in sessions)
            if (now - entry.Value.Updated > TimeSpan.FromSeconds(12))
                sessions.TryRemove(entry);

        var current = sessions.Values.OrderByDescending(x => x.Media.Focused)
            .ThenByDescending(x => x.Started).ThenByDescending(x => x.Updated).FirstOrDefault();
        if (current is null) return null;
        var media = current.Media;
        double position = Math.Max(0, media.Position + (now - current.Updated).TotalSeconds * media.Rate);
        if (media.Duration > 0) position = Math.Min(position, media.Duration);
        return new(media.Title!, media.Artist ?? "", media.Source ?? "", media.Video, position, media.Duration,
            media.Rate, PublicArtwork(media.Artwork));
    }

    public static string? PublicArtwork(string? value)
    {
        if (value is not { Length: <= 256 } ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.IsLoopback ||
            !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort ||
            new[] { ".local", ".localhost", ".internal", ".test", ".lan" }.Any(
                suffix => uri.Host.TrimEnd('.').EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            return null;
        return uri.AbsoluteUri.Length <= 256 ? uri.AbsoluteUri : null;
    }
}

internal sealed class WindowsMedia
{
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? lastSession;
    private string? artworkKey;
    private BitmapImage? localArtwork;
    private TimeSpan lastPosition;
    private DateTimeOffset lastPositionAt;
    private double lastRate;
    private string? timelineKey;
    private GlobalSystemMediaTransportControlsSession? lastTimelineSession;

    public async Task<NowPlaying?> GetAsync(bool allowBrowser, bool showArtwork)
    {
        try
        {
            manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var preferred = manager.GetCurrentSession();
            var candidates = manager.GetSessions().OrderByDescending(s => Equals(s, preferred));
            foreach (var session in candidates)
            {
                try
                {
                    var playing = session.GetPlaybackInfo();
                    if (playing.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        continue;
                    var source = FriendlyName(session.SourceAppUserModelId);
                    if (!allowBrowser && IsBrowser(source)) continue;
                    var info = await session.TryGetMediaPropertiesAsync();
                    if (string.IsNullOrWhiteSpace(info.Title)) continue;

                    var key = string.Join('\u001f', session.SourceAppUserModelId, info.Title, info.Artist, info.AlbumTitle);
                    if (showArtwork && (artworkKey != key || !Equals(lastSession, session)))
                    {
                        artworkKey = key;
                        localArtwork = await ReadArtworkAsync(info);
                    }
                    lastSession = session;
                    var timeline = session.GetTimelineProperties();
                    var now = DateTimeOffset.UtcNow;
                    var rate = playing.PlaybackRate is > 0 and <= 16 ? playing.PlaybackRate.Value : 1;
                    if (timelineKey != key || !Equals(lastTimelineSession, session) ||
                        lastPosition != timeline.Position || lastRate != rate)
                    {
                        DateTimeOffset updated = timeline.LastUpdatedTime;
                        lastPositionAt = updated == default || updated > now ||
                            (timelineKey != key && now - updated > TimeSpan.FromSeconds(10)) ? now : updated;
                    }
                    timelineKey = key;
                    lastTimelineSession = session;
                    lastPosition = timeline.Position;
                    lastRate = rate;
                    double position = (timeline.Position - timeline.StartTime).TotalSeconds;
                    double duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
                    position = Math.Max(0, position + Math.Max(0, (now - lastPositionAt).TotalSeconds) * rate);
                    if (duration > 0) position = Math.Min(position, duration);
                    bool video = info.PlaybackType == MediaPlaybackType.Video ||
                        (info.PlaybackType is null or MediaPlaybackType.Unknown && IsBrowser(source) &&
                            string.IsNullOrWhiteSpace(info.Artist));
                    return new(info.Title, info.Artist, source, video, position, duration, rate,
                        LocalArtwork: showArtwork ? localArtwork : null);
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    // Players can close or replace a WinRT session between calls.
                }
            }
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            manager = null;
        }
        timelineKey = null;
        return null;
    }

    private static async Task<BitmapImage?> ReadArtworkAsync(GlobalSystemMediaTransportControlsSessionMediaProperties info)
    {
        try
        {
            if (info.Thumbnail is null) return null;
            using var thumbnail = await info.Thumbnail.OpenReadAsync();
            if (thumbnail.Size is 0 or > 8_000_000) return null;
            using var stream = thumbnail.AsStreamForRead();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException
            or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsBrowser(string name) => name is "Chrome" or "Edge" or "Яндекс Браузер"
        or "Firefox" or "Brave" or "Vivaldi" or "Opera" or "Chromium";

    private static string FriendlyName(string id)
    {
        var normalized = id.ToLowerInvariant();
        if (normalized.Contains("yandexmusic") || normalized.Contains("yandex.music") ||
            normalized.Contains("yandex-music") || normalized.Contains("yandex music")) return "Яндекс Музыка";
        if (normalized.Contains("yandex") && normalized.Contains("browser")) return "Яндекс Браузер";
        if (normalized.Contains("spotify")) return "Spotify";
        if (normalized.Contains("firefox")) return "Firefox";
        if (normalized.Contains("chrome")) return "Chrome";
        if (normalized.Contains("chromium")) return "Chromium";
        if (normalized.Contains("msedge") || normalized.Contains("microsoftedge")) return "Edge";
        if (normalized.Contains("brave")) return "Brave";
        if (normalized.Contains("vivaldi")) return "Vivaldi";
        if (normalized.Contains("opera")) return "Opera";
        var name = id.Split('!')[0];
        name = Path.GetFileNameWithoutExtension(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe");
        return string.IsNullOrWhiteSpace(name) ? "Windows" : name;
    }
}

internal static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}
