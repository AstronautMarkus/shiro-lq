using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using shiro_lq.Models;

namespace shiro_lq.Data;

// Copies every channel's public videos from its YouTube RSS feed (public, no API key) into the videos table:
// when the app starts, every 15 minutes after that, and when the panel asks.
// The feed only has the latest 15 videos: the site keeps every one it has seen, but older ones never come in.
// It also keeps each channel's avatar and stats (Profile), so the site shows them without visitors loading anything from YouTube.
public partial class YouTubeSync(ChannelStore channels, VideoStore videos, ILogger<YouTubeSync> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    // Spanish: the stats come as YouTube writes them ("46.8 M de suscriptores"), in whatever language it is asked for.
    private static readonly HttpClient Http = new() { DefaultRequestHeaders = { AcceptLanguage = { new("es-419") } } };
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom", Yt = "http://www.youtube.com/xml/schemas/2015";

    // One channel at a time: the timer and the panel's button would otherwise rewrite the same rows at once.
    private readonly SemaphoreSlim gate = new(1, 1);
    // Channel link -> channel id (UC...). An @handle link needs the channel's page (~2.5 MB) to find it: once per link while the app runs.
    private readonly Dictionary<string, string> ids = [];
    // Channel id -> its profile. In memory only: the first sync after a restart fetches it again.
    private readonly ConcurrentDictionary<int, Profile> profiles = new();

    // What the site shows from a channel's YouTube page. Avatar (served by /channels/{id}/avatar) is null until fetching it works;
    // Stats is null when YouTube changed the page's shape. RefreshAt is when the next sync fetches the page again.
    public sealed record Profile(string ChannelUrl, byte[]? Avatar, string? AvatarType, string? Stats, DateTime RefreshAt);

    // Null until a sync got it.
    public Profile? GetProfile(int channelId) => profiles.GetValueOrDefault(channelId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await SyncAllAsync(stoppingToken);
            }
            // An exception out of here would stop the whole app: log it and try again on the next tick.
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(e, "Syncing the YouTube channels failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // The names of the channels that failed (each one logged). One broken link doesn't stop the rest.
    public async Task<List<string>> SyncAllAsync(CancellationToken cancellationToken = default)
    {
        var failed = new List<string>();
        foreach (var channel in await channels.GetAllAsync())
            if (!await SyncAsync(channel, cancellationToken)) failed.Add(channel.Name);
        return failed;
    }

    // False when it failed (logged): a wrong link, YouTube down, no internet... The site then keeps the videos it had.
    public async Task<bool> SyncAsync(Channel channel, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await videos.SaveLatestAsync(channel.Id, await FetchAsync(channel, cancellationToken));
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Syncing channel {Id} ({Url}) failed", channel.Id, channel.Url);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<Video>> FetchAsync(Channel channel, CancellationToken cancellationToken)
    {
        var id = channel.YouTubeId ?? ids.GetValueOrDefault(channel.Url);
        var profile = profiles.GetValueOrDefault(channel.Id);
        // The channel's page has the id of an @handle link and the profile: fetched only when one of them is missing or due.
        if (id is null || profile is null || profile.ChannelUrl != channel.Url || profile.RefreshAt < DateTime.UtcNow)
        {
            var page = await Http.GetStringAsync(channel.Url, cancellationToken);
            id ??= ids[channel.Url] = CanonicalRegex().Match(page) is { Success: true } match
                ? match.Groups[1].Value
                : throw new InvalidOperationException($"No YouTube channel at {channel.Url}");
            profiles[channel.Id] = await FetchProfileAsync(channel, page, profile, cancellationToken);
        }

        using var response = await Http.GetAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={id}", cancellationToken);
        // A channel with no videos yet has no feed. Nothing is saved, so nothing is lost either if YouTube just hiccuped.
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();
        var feed = await XDocument.LoadAsync(await response.Content.ReadAsStreamAsync(cancellationToken), LoadOptions.None, cancellationToken);
        return feed.Root!.Elements(Atom + "entry").Select(entry => new Video
        {
            Id = (string)entry.Element(Yt + "videoId")!,
            ChannelId = channel.Id,
            Title = (string)entry.Element(Atom + "title")!,
            PublishedAt = ((DateTimeOffset)entry.Element(Atom + "published")!).UtcDateTime,
        }).ToList();
    }

    // Never throws: a missing profile must not stop the videos. A success waits a day for the next fetch; a failed avatar keeps
    // what it had (same link only) and tries again in an hour, so a broken page isn't downloaded every 15 minutes.
    private async Task<Profile> FetchProfileAsync(Channel channel, string page, Profile? old, CancellationToken cancellationToken)
    {
        var kept = old?.ChannelUrl == channel.Url ? old : null;
        var stats = ReadStats(channel, page) ?? kept?.Stats;
        try
        {
            var url = AvatarRegex().Match(page) is { Success: true } match
                ? match.Groups[1].Value
                : throw new InvalidOperationException("No avatar on the channel's page");
            // The page links it at 900px; =s192 asks YouTube for 192px (shown at 96px, 2x for sharp screens).
            using var response = await Http.GetAsync(SizeRegex().Replace(url, "=s192"), cancellationToken);
            response.EnsureSuccessStatusCode();
            // No SVG: it's served inline from this site, and an SVG can carry scripts.
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not ("image/jpeg" or "image/png" or "image/webp")) throw new InvalidOperationException($"The avatar is {type}");
            return new(channel.Url, await response.Content.ReadAsByteArrayAsync(cancellationToken), type, stats, DateTime.UtcNow.AddDays(1));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Fetching the avatar of channel {Id} ({Url}) failed", channel.Id, channel.Url);
            return new(channel.Url, kept?.Avatar, kept?.AvatarType, stats, DateTime.UtcNow.AddHours(1));
        }
    }

    // The line under the name on the channel's page: "@handle · 46.8 M de suscriptores · 1.7 K videos" (YouTube leaves out
    // what the channel hides). Read from the page's ytInitialData JSON; null (logged) when YouTube changed its shape.
    private string? ReadStats(Channel channel, string page)
    {
        try
        {
            const string start = "var ytInitialData = ";
            var from = page.IndexOf(start, StringComparison.Ordinal);
            if (from < 0) throw new InvalidOperationException("No ytInitialData on the channel's page");
            from += start.Length;
            var data = JsonNode.Parse(page[from..page.IndexOf(";</script>", from, StringComparison.Ordinal)])!;
            var rows = data["header"]!["pageHeaderRenderer"]!["content"]!["pageHeaderViewModel"]!["metadata"]!["contentMetadataViewModel"]!["metadataRows"]!.AsArray();
            return string.Join(" · ", rows.SelectMany(row => row?["metadataParts"] as JsonArray ?? new JsonArray()).Select(part => (string)part!["text"]!["content"]!));
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Reading the stats of channel {Id} ({Url}) failed", channel.Id, channel.Url);
            return null;
        }
    }

    // <meta property="og:image" content="https://yt3.googleusercontent.com/...=s900-c-k-c0x00ffffff-no-rj">.
    // Only YouTube's image hosts: the server downloads whatever this matches.
    [GeneratedRegex(@"<meta property=""og:image"" content=""(https://yt3\.(?:googleusercontent|ggpht)\.com/[^""]+)""")]
    private static partial Regex AvatarRegex();

    [GeneratedRegex(@"=s\d+")]
    private static partial Regex SizeRegex();

    // Every channel page says which channel it is: <link rel="canonical" href="https://www.youtube.com/channel/UC...">.
    [GeneratedRegex(@"<link rel=""canonical"" href=""https://www\.youtube\.com/channel/(UC[\w-]{22})""")]
    private static partial Regex CanonicalRegex();
}
