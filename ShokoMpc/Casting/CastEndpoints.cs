using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;

namespace ShokoMpc.Casting;

internal static class CastEndpoints
{
    private const string NotConfigured = "Set up TV casting in the plugin settings.";
    private const string InvalidRequest = "Invalid cast request.";
    internal const string FileUnavailable = "This file is unavailable to your Shoko account.";
    internal const string MultiPartEpisode = "Multi-part episodes can't play on the TV yet.";
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private static readonly Regex capability = new("[0-9a-fA-F]{64}");

    private sealed record StartRequest(int[] FileIds, JsonElement TargetId);

    public static Task Start(HttpContext context) => RunSignedIn(context, StartCast);
    public static Task GetStatus(HttpContext context) => RunSignedIn(context, WriteStatus);
    public static Task GetTargets(HttpContext context) => RunSignedIn(context, WriteTargets);
    public static Task Stop(HttpContext context) => RunSignedIn(context, StopCast);

    internal static async Task WriteStatus(HttpContext context)
    {
        if (await ReadSettings(context) is not { } settings)
        {
            return;
        }

        var status = await Agent(context).GetStatusAsync(context.RequestAborted);
        await WriteStatus(context, status, settings);
    }

    internal static Task WriteStatus(HttpContext context, CastStatus status, CastSettings settings)
        => context.Response.WriteAsJsonAsync(new
        {
            state = status.State.ToString().ToLowerInvariant(),
            title = SafeStatusText(status.Title, settings.AgentSecret),
            positionSeconds = status.PositionSeconds,
            error = SafeStatusText(status.Error, settings.AgentSecret),
            target = CastTarget.IsValidId(status.Target) ? status.Target : null,
            paused = status.Paused ?? false,
            durationSeconds = status.DurationSeconds,
            opening = status.Opening
        }, json, context.RequestAborted);

    internal static async Task WriteTargets(HttpContext context)
    {
        if (await ReadSettings(context) is null)
        {
            return;
        }

        var targets = await Agent(context).GetTargetsAsync(context.RequestAborted);
        await context.Response.WriteAsJsonAsync(targets.Where(target => target.Kind != "hub"), json, context.RequestAborted);
    }

    internal static async Task StopCast(HttpContext context)
    {
        if (await ReadSettings(context) is null)
        {
            return;
        }

        await Agent(context).StopAsync(context.RequestAborted);
        await WriteState(context, "stopping");
    }

    internal static Task RunSignedIn(HttpContext context, Func<HttpContext, Task> action)
        => Run(context, () =>
        {
            if (string.IsNullOrWhiteSpace(context.Request.Headers["apikey"]) &&
                !context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Error(context, 401, "Sign in to Shoko before starting playback.");
            }

            return action(context);
        });

    internal static async Task Run(HttpContext context, Func<Task> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        try
        {
            await action();
        }
        catch (CastAgentUnavailableException)
        {
            await Error(context, 502, CastAgentClient.UnavailableMessage);
        }
    }

    private static async Task StartCast(HttpContext context)
    {
        var request = await ReadRequest(context);
        if (request is null)
        {
            return;
        }

        var services = context.RequestServices;
        var user = services.GetRequiredService<IUserService>().GetUserFromHttpContext(context);
        var videoService = services.GetRequiredService<IVideoService>();
        var videos = request.FileIds.Select(videoService.GetVideoByID).ToArray();
        if (videos.Any(video => !PlaybackEndpoints.CanPlay(user, video)))
        {
            await Error(context, 404, FileUnavailable);
            return;
        }

        if (videos.Length > 1)
        {
            await Error(context, 400, MultiPartEpisode);
            return;
        }

        var targetId = request.TargetId.ValueKind == JsonValueKind.String ? request.TargetId.GetString() : null;
        await StartVideoCast(context, user!, videos[0]!, request.FileIds[0], targetId);
    }

    internal static async Task StartVideoCast(HttpContext context, IUser user, IVideo video, int fileId, string? targetId)
    {
        if (await ReadSettings(context) is not { } settings)
        {
            return;
        }

        CastRequest cast;
        try
        {
            cast = await CreateCastRequest(context, settings.LanBaseUrl, user, video, fileId, targetId);
        }
        catch (InvalidOperationException)
        {
            await Error(context, 429, "Playback session limit reached.");
            return;
        }

        try
        {
            await Agent(context).StartAsync(cast, context.RequestAborted);
        }
        catch (CastTargetRejectedException error)
        {
            await Error(context, 400, error.Message);
            return;
        }

        await WriteState(context, "connecting");
    }

    internal static async Task<CastSettings?> ReadSettings(HttpContext context)
    {
        var settings = context.RequestServices.GetRequiredService<ICastSettingsSource>().Read();
        if (settings is null)
        {
            await Error(context, 503, NotConfigured);
        }

        return settings;
    }

    private static async Task<StartRequest?> ReadRequest(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > CastAgentClient.MaxRequestBytes)
        {
            await Error(context, 413, "Request too large.");
            return null;
        }

        if (!request.HasJsonContentType())
        {
            await Error(context, 400, InvalidRequest);
            return null;
        }

        StartRequest? payload;
        try
        {
            // Read one extra byte so requests without a Content-Length are limited too.
            var body = new byte[CastAgentClient.MaxRequestBytes + 1];
            var length = await request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, context.RequestAborted);
            if (length > CastAgentClient.MaxRequestBytes)
            {
                await Error(context, 413, "Request too large.");
                return null;
            }

            payload = JsonSerializer.Deserialize<StartRequest>(body.AsSpan(0, length), json);
            if (payload is { TargetId.ValueKind: not JsonValueKind.Undefined } &&
                (payload.TargetId.ValueKind != JsonValueKind.String || !CastTarget.IsValidId(payload.TargetId.GetString())))
            {
                await Error(context, 400, InvalidRequest);
                return null;
            }
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        {
            await Error(context, 413, "Request too large.");
            return null;
        }
        catch (Exception error) when (error is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            await Error(context, 400, InvalidRequest);
            return null;
        }

        if (payload?.FileIds is not { Length: > 0 and <= 16 } || payload.FileIds.Any(id => id <= 0))
        {
            await Error(context, 400, "Choose between one and sixteen files.");
            return null;
        }

        return payload;
    }

    private static async Task<CastRequest> CreateCastRequest(HttpContext context, Uri lanBaseUrl, IUser user,
        IVideo video, int fileId, string? targetId)
    {
        var services = context.RequestServices;
        var lanPrefix = lanBaseUrl.AbsoluteUri.TrimEnd('/') + Plugin.BasePath;
        var title = PlaybackEndpoints.DisplayFileName(video);
        var streamToken = services.GetRequiredService<PlaybackTokens>().IssueStream(user.LocalID, fileId);
        var sessions = services.GetRequiredService<CompletionSessions>();
        await sessions.ProgressGate.WaitAsync(context.RequestAborted);
        try
        {
            var sessionToken = sessions.Issue(user.LocalID, [fileId]);
            var data = services.GetRequiredService<IUserDataService>();
            var startSeconds = data.GetVideoUserData(video, user)?.ProgressPosition.TotalSeconds ?? 0;
            return new($"{lanPrefix}/stream/{streamToken}/{Uri.EscapeDataString(title)}", title, startSeconds,
                $"{lanPrefix}/progress/{sessionToken}/0", $"{lanPrefix}/complete/{sessionToken}/0", targetId);
        }
        finally
        {
            sessions.ProgressGate.Release();
        }
    }

    internal static ICastAgent Agent(HttpContext context) => context.RequestServices.GetRequiredService<ICastAgent>();

    private static Task WriteState(HttpContext context, string state)
    {
        context.Response.StatusCode = 202;
        return context.Response.WriteAsJsonAsync(new { state }, json, context.RequestAborted);
    }

    internal static Task Error(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error }, json, context.RequestAborted);
    }

    private static string? SafeStatusText(string? text, string secret)
        => text is null ? null : capability.Replace(text.Replace(secret, "[redacted]", StringComparison.Ordinal), "[redacted]");
}
