using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace ShokoMpc.Casting;

internal static class HubEndpoints
{
    private const string InvalidRequest = "Invalid hub request.";
    private const string Expired = "This link has expired. Say \"Hey Google, anime\" again.";
    private const string SeriesUnavailable = "This series is unavailable.";
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);

    public static Task Open(HttpContext context) => CastEndpoints.RunSignedIn(context, OpenPage);
    public static Task Session(HttpContext context) => CastEndpoints.Run(context, () => RedeemCode(context));
    public static Task Continue(HttpContext context) => WithSession(context, ContinueWatching);
    public static Task Series(HttpContext context) => WithSession(context, ListSeries);
    public static Task SeriesDetail(HttpContext context) => WithSession(context, WriteSeriesDetail);
    public static Task Poster(HttpContext context) => WithSession(context, WritePoster);
    public static Task Start(HttpContext context) => WithSession(context, StartCast);
    public static Task Targets(HttpContext context) => WithSession(context, (c, _) => CastEndpoints.WriteTargets(c));
    public static Task Status(HttpContext context) => WithSession(context, (c, _) => CastEndpoints.WriteStatus(c));
    public static Task Stop(HttpContext context) => WithSession(context, (c, _) => CastEndpoints.StopCast(c));
    public static Task Control(HttpContext context) => WithSession(context, (c, _) => ControlCast(c));

    private static async Task OpenPage(HttpContext context)
    {
        if (await ReadBody(context, allowEmpty: true) is not { } body)
        {
            return;
        }

        string? hubId = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("hubId", out var target))
        {
            hubId = ReadString(target);
            if (!CastTarget.IsValidId(hubId) || !CastTarget.IsHubId(hubId))
            {
                await CastEndpoints.Error(context, 400, InvalidRequest);
                return;
            }
        }
        else if (body.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            await CastEndpoints.Error(context, 400, InvalidRequest);
            return;
        }

        var user = context.RequestServices.GetRequiredService<IUserService>().GetUserFromHttpContext(context);
        if (user is null)
        {
            await CastEndpoints.Error(context, 401, "Sign in to Shoko before starting playback.");
            return;
        }

        if (await CastEndpoints.ReadSettings(context) is not { } settings)
        {
            return;
        }

        var agent = CastEndpoints.Agent(context);
        if (hubId is null)
        {
            var targets = await agent.GetTargetsAsync(context.RequestAborted);
            var hubs = targets.Where(target => target.Kind == "hub");
            hubId = (hubs.FirstOrDefault(target => target.Available) ?? hubs.FirstOrDefault())?.Id;
            if (hubId is null)
            {
                await CastEndpoints.Error(context, 404, "No Nest Hub was found.");
                return;
            }
        }

        string code;
        try
        {
            code = Sessions(context).IssueCode(user.LocalID);
        }
        catch (InvalidOperationException)
        {
            await CastEndpoints.Error(context, 429, "Hub session limit reached.");
            return;
        }

        var url = new Uri(settings.LanBaseUrl.AbsoluteUri.TrimEnd('/') + Plugin.BasePath + "/hub/?code=" + code);
        try
        {
            await agent.OpenPageAsync(hubId, url, context.RequestAborted);
        }
        catch (HubUnreachableException)
        {
            await CastEndpoints.Error(context, 502, CastAgentClient.HubUnreachableMessage);
            return;
        }
        catch (CastTargetRejectedException error)
        {
            await CastEndpoints.Error(context, 400, error.Message);
            return;
        }

        await WriteJson(context, new { state = "sent" });
    }

    private static async Task RedeemCode(HttpContext context)
    {
        if (await ReadBody(context) is not { } body)
        {
            return;
        }

        var token = Sessions(context).Redeem(StringProperty(body, "code"));
        if (token is null)
        {
            await CastEndpoints.Error(context, 410, Expired);
            return;
        }

        await WriteJson(context, new { token });
    }

    private static Task WithSession(HttpContext context, Func<HttpContext, IUser, Task> action)
        => CastEndpoints.Run(context, () =>
        {
            var userId = Sessions(context).FindUser(context.Request.Headers["X-Hub-Token"].ToString());
            var user = userId is { } id ? context.RequestServices.GetRequiredService<IUserService>().GetUserByID(id) : null;
            return user is null ? CastEndpoints.Error(context, 401, Expired) : action(context, user);
        });

    private static Task ContinueWatching(HttpContext context, IUser user)
    {
        var data = context.RequestServices.GetRequiredService<IUserDataService>();
        var items = data.GetVideoUserDataForUser(user)
            .Where(item => item.ProgressPosition > TimeSpan.Zero && !item.IsWatched)
            .OrderByDescending(item => item.LastUpdatedAt)
            .Select(item => (Episode: item.Video?.Episodes?.FirstOrDefault(), item.ProgressPosition))
            .Where(item => item.Episode is { IsHidden: false } episode && user.IsAllowedToSee(episode.Series))
            .Take(10)
            .Select(item =>
            {
                var episode = item.Episode!;
                return new
                {
                    episodeId = episode.LocalID,
                    seriesId = episode.Series.LocalID,
                    seriesTitle = episode.Series.Title,
                    episodeTitle = episode.Title,
                    number = episode.EpisodeNumber,
                    positionSeconds = item.ProgressPosition.TotalSeconds
                };
            }).ToArray();
        return WriteJson(context, items);
    }

    private static Task ListSeries(HttpContext context, IUser user)
    {
        var query = context.Request.Query;
        if (!ReadPageValue(query, "offset", 0, 0, int.MaxValue, out var offset) ||
            !ReadPageValue(query, "limit", 60, 1, 100, out var limit))
        {
            return CastEndpoints.Error(context, 400, InvalidRequest);
        }

        var series = Metadata(context).GetAllShokoSeries().Where(user.IsAllowedToSee)
            .OrderBy(series => series.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(series => series.LocalID)
            .ToArray();
        var items = series.Skip(offset).Take(limit).Select(item => new
        {
            id = item.LocalID,
            item.Title,
            poster = item.PrimaryImage?.IsAvailable == true
        }).ToArray();
        return WriteJson(context, new { total = series.Length, offset, items });
    }

    private static Task WriteSeriesDetail(HttpContext context, IUser user)
    {
        var series = VisibleSeries(context, user);
        if (series is null)
        {
            return CastEndpoints.Error(context, 404, SeriesUnavailable);
        }

        var data = context.RequestServices.GetRequiredService<IUserDataService>();
        var episodes = series.Episodes.Where(episode => !episode.IsHidden)
            .OrderBy(episode => episode.Type switch { EpisodeType.Episode => 0, EpisodeType.Special => 1, _ => 2 })
            .ThenBy(episode => episode.Type)
            .ThenBy(episode => episode.EpisodeNumber)
            .Select(episode =>
            {
                var videos = episode.Videos;
                var video = videos.FirstOrDefault();
                return new
                {
                    id = episode.LocalID,
                    episode.Title,
                    number = episode.EpisodeNumber,
                    type = episode.Type.ToString().ToLowerInvariant(),
                    watched = data.GetEpisodeUserData(episode, user)?.IsWatched == true,
                    positionSeconds = video is null ? 0 : data.GetVideoUserData(video, user)?.ProgressPosition.TotalSeconds ?? 0,
                    playable = videos.Count > 0
                };
            }).ToArray();
        var nextEpisodeId = episodes.FirstOrDefault(episode => episode.type == "episode" && episode.playable && !episode.watched)?.id;
        return WriteJson(context, new
        {
            id = series.LocalID,
            series.Title,
            poster = series.PrimaryImage?.IsAvailable == true,
            nextEpisodeId,
            episodes
        });
    }

    private static async Task WritePoster(HttpContext context, IUser user)
    {
        var image = VisibleSeries(context, user)?.PrimaryImage;
        if (image is not { IsAvailable: true } || image.GetStream() is not { } stream)
        {
            await CastEndpoints.Error(context, 404, SeriesUnavailable);
            return;
        }

        await using (stream)
        {
            context.Response.ContentType = image.ContentType;
            context.Response.Headers.CacheControl = "private, max-age=86400";
            context.Response.Headers.Vary = "X-Hub-Token";
            await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static async Task StartCast(HttpContext context, IUser user)
    {
        if (await ReadBody(context) is not { } body)
        {
            return;
        }

        var targetId = StringProperty(body, "targetId");
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("episodeId", out var episodeValue) ||
            episodeValue.ValueKind != JsonValueKind.Number || !episodeValue.TryGetInt32(out var episodeId) ||
            episodeId <= 0 || !CastTarget.IsValidId(targetId) || CastTarget.IsHubId(targetId))
        {
            await CastEndpoints.Error(context, 400, InvalidRequest);
            return;
        }

        var episode = Metadata(context).GetShokoEpisodeByID(episodeId);
        if (episode is not { IsHidden: false } || !user.IsAllowedToSee(episode.Series))
        {
            await CastEndpoints.Error(context, 404, "This episode is unavailable.");
            return;
        }

        var videos = episode.Videos;
        if (videos.Count == 0)
        {
            await CastEndpoints.Error(context, 404, "This episode has no file to play.");
            return;
        }

        if (videos.Count > 1)
        {
            await CastEndpoints.Error(context, 400, CastEndpoints.MultiPartEpisode);
            return;
        }

        var video = videos[0];
        if (!PlaybackEndpoints.CanPlay(user, video))
        {
            await CastEndpoints.Error(context, 404, CastEndpoints.FileUnavailable);
            return;
        }

        await CastEndpoints.StartVideoCast(context, user, video, video.LocalID, targetId);
    }

    private static async Task ControlCast(HttpContext context)
    {
        if (await ReadBody(context) is not { } body)
        {
            return;
        }

        var action = StringProperty(body, "action");
        if (action is null)
        {
            await CastEndpoints.Error(context, 400, InvalidRequest);
            return;
        }

        var fields = body.EnumerateObject().Count();
        int? seconds = null;
        double? positionSeconds = null;
        switch (action)
        {
            case "pause" or "resume" when fields == 1:
                break;
            case "skip" when fields == 2 && body.TryGetProperty("seconds", out var skip) &&
                skip.ValueKind == JsonValueKind.Number && skip.TryGetInt32(out var offset) &&
                offset is >= -600 and <= 600 and not 0:
                seconds = offset;
                break;
            case "seek" when fields == 2 && body.TryGetProperty("positionSeconds", out var seek) &&
                seek.ValueKind == JsonValueKind.Number && seek.TryGetDouble(out var position) &&
                double.IsFinite(position) && position >= 0:
                positionSeconds = position;
                break;
            default:
                await CastEndpoints.Error(context, 400, InvalidRequest);
                return;
        }

        if (await CastEndpoints.ReadSettings(context) is not { } settings)
        {
            return;
        }

        CastStatus status;
        try
        {
            var agent = CastEndpoints.Agent(context);
            status = positionSeconds is { } position
                ? await agent.SeekAsync(position, context.RequestAborted)
                : await agent.ControlAsync(action, seconds, context.RequestAborted);
        }
        catch (CastControlRejectedException error)
        {
            await CastEndpoints.Error(context, error.Status, error.Message);
            return;
        }

        context.Response.StatusCode = 202;
        await CastEndpoints.WriteStatus(context, status, settings);
    }

    private static async Task<JsonElement?> ReadBody(HttpContext context, bool allowEmpty = false)
    {
        var request = context.Request;
        if (request.ContentLength > CastAgentClient.MaxRequestBytes)
        {
            await CastEndpoints.Error(context, 413, "Request too large.");
            return null;
        }

        try
        {
            var bytes = new byte[CastAgentClient.MaxRequestBytes + 1];
            var length = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, context.RequestAborted);
            if (length > CastAgentClient.MaxRequestBytes)
            {
                await CastEndpoints.Error(context, 413, "Request too large.");
                return null;
            }

            if (length == 0 && allowEmpty)
            {
                return default(JsonElement);
            }

            if (request.HasJsonContentType())
            {
                return JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, length), json);
            }
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        {
            await CastEndpoints.Error(context, 413, "Request too large.");
            return null;
        }
        catch (Exception error) when (error is JsonException or BadHttpRequestException)
        {
            await CastEndpoints.Error(context, 400, InvalidRequest);
            return null;
        }

        await CastEndpoints.Error(context, 400, InvalidRequest);
        return null;
    }

    private static string? ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? StringProperty(JsonElement body, string name)
        => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? ReadString(value) : null;

    private static bool ReadPageValue(IQueryCollection query, string key, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return !query.TryGetValue(key, out var values) ||
            (values.Count == 1 && int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                value >= min && value <= max);
    }

    private static IShokoSeries? VisibleSeries(HttpContext context, IUser user)
        => context.Request.RouteValues["id"] is string rawId && int.TryParse(rawId, out var id) &&
            Metadata(context).GetShokoSeriesByID(id) is { } series && user.IsAllowedToSee(series) ? series : null;

    private static IMetadataService Metadata(HttpContext context) => context.RequestServices.GetRequiredService<IMetadataService>();
    private static HubSessions Sessions(HttpContext context) => context.RequestServices.GetRequiredService<HubSessions>();

    private static Task WriteJson<T>(HttpContext context, T data)
        => context.Response.WriteAsJsonAsync(data, json, context.RequestAborted);
}
