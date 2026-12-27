using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using ShokoMpc;
using ShokoMpc.Casting;

var passed = 0;
void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); Console.WriteLine("PASS: " + label); passed++; }
var clock = new FakeClock();
var tokens = new PlaybackTokens(clock);
var launch = tokens.IssueLaunch(1, [9]);
Check(tokens.Redeem(launch)?.FileIds[0] == 9 && tokens.Redeem(launch) is null, "launch is single-use");
launch = tokens.IssueLaunch(1, [9]); clock.Now = clock.Now.AddSeconds(91);
Check(tokens.Redeem(launch) is null, "launch expires after ninety seconds");
var streamToken = tokens.IssueStream(1, 9); clock.Now = clock.Now.AddHours(13);
Check(tokens.FindStream(streamToken) is null, "stream session expires");
Check(tokens.Redeem("../invalid") is null && tokens.FindStream("invalid") is null, "malformed tokens rejected");

bool permitted = true;
bool isAdmin = true; // contract v1.5 (R23)
var savedWatches = new List<(int File, int User)>();
var bookmarks = new Dictionary<(int File, int User), double>();
var positionWrites = 0;
var series = Stub.Make<IShokoSeries>((_, _) => null);
IShokoSeries? hubHiddenSeries = null; // contract v2.3 (CR-12)
var user = Stub.Make<IUser>((m, a) => m.Name switch { "get_LocalID" => 7, "get_IsAdmin" => isAdmin,
    "IsAllowedToSee" => permitted && !ReferenceEquals(a![0], hubHiddenSeries), _ => null });
var video = Stub.Make<IVideo>((m, _) => m.Name switch {
    "get_LocalID" => 9, "get_EarliestKnownName" => "[Group] Show - 01 日本語.mkv", "get_Series" => (IReadOnlyList<IShokoSeries>)new[] { series },
    "GetStream" => new MemoryStream(Encoding.UTF8.GetBytes("0123456789")), _ => null });
var users = Stub.Make<IUserService>((m, _) => m.Name is "GetUserFromHttpContext" or "GetUserByID" ? user : null);
var secondVideo = Stub.Make<IVideo>((m, _) => m.Name switch { "get_LocalID" => 10, "get_Series" => (IReadOnlyList<IShokoSeries>)new[] { series }, _ => null });
var hubVideos = new Dictionary<int, IVideo>(); // contract v2.3 (CR-12)
var videos = Stub.Make<IVideoService>((m, a) => m.Name == "GetVideoByID" ? (int)a![0]! switch { 9 => video, 10 => secondVideo, var id => hubVideos.GetValueOrDefault(id) } : null);
var hubProgress = new List<IVideoUserData>(); // contract v2.3 (CR-12)
var userData = Stub.Make<IUserDataService>((m, a) => {
    if (m.Name == "GetVideoUserDataForUser") return ((IUser)a![0]!).LocalID == 7 ? hubProgress.ToArray() : Array.Empty<IVideoUserData>();
    if (m.Name == "GetEpisodeUserData") return ((IShokoEpisode)a![0]!).GetUserData((IUser)a[1]!);
    if (m.Name == "GetVideoUserData")
    {
        var key = (((IVideo)a![0]!).LocalID, ((IUser)a[1]!).LocalID);
        return Stub.Make<IVideoUserData>((property, _) => property.Name == "get_ProgressPosition" ? TimeSpan.FromSeconds(bookmarks.GetValueOrDefault(key)) : null);
    }
    if (m.Name == "SaveVideoUserData")
    {
        var update = (VideoUserDataUpdate)a![2]!;
        if (update.ApplyCompletionThreshold != false) throw new Exception("Progress must preserve the plugin's ninety-percent rule.");
        bookmarks[(((IVideo)a[0]!).LocalID, ((IUser)a[1]!).LocalID)] = update.ProgressPosition!.Value.TotalSeconds;
        positionWrites++;
        return Task.FromResult<IVideoUserData>(null!);
    }
    if (m.Name != "SetVideoWatchedStatus") return null;
    savedWatches.Add((((IVideo)a![0]!).LocalID, ((IUser)a[1]!).LocalID));
    return Task.FromResult<IVideoUserData>(null!);
});
// ---- TVCAST-001 contract v2.3 (CR-12 stage 2) fixtures: the Shoko library as the Hub sees it. ----
// Stubs answer only the members listed here; the implementation must not need others.
var hubClock = new FakeClock();
var hubSessions = new HubSessions(hubClock);
var hubWatched = new HashSet<int> { 101 };
var poster = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
var hubImage = Stub.Make<IImage>((m, _) => m.Name switch { "get_ContentType" => "image/jpeg", "get_IsAvailable" => true,
    "GetStream" => new MemoryStream(poster), _ => null });
IShokoEpisode HubEpisode(int id, string title, int number, EpisodeType type, bool hidden, Func<IVideo[]> files, Func<IShokoSeries> owner)
    => Stub.Make<IShokoEpisode>((m, a) => m.Name switch {
        "get_LocalID" => id, "get_Title" => title, "get_EpisodeNumber" => number, "get_Type" => type, "get_IsHidden" => hidden,
        "get_Videos" => (IReadOnlyList<IVideo>)files(), "get_Series" => owner(), "get_ShokoSeriesID" => owner().LocalID,
        "GetUserData" => Stub.Make<IEpisodeUserData>((p, _) => p.Name == "get_IsWatched" ? hubWatched.Contains(id) : null), _ => null });
IShokoSeries HubSeries(int id, string title, IImage? image, Func<IShokoEpisode[]> episodes)
    => Stub.Make<IShokoSeries>((m, _) => m.Name switch {
        "get_LocalID" => id, "get_Title" => title, "get_PrimaryImage" => image, "get_Episodes" => episodes(), _ => null });
IVideo HubVideo(int id, string name, Func<IShokoSeries> owner, Func<IShokoEpisode[]> episodes)
    => Stub.Make<IVideo>((m, _) => m.Name switch {
        "get_LocalID" => id, "get_EarliestKnownName" => name, "get_Series" => (IReadOnlyList<IShokoSeries>)new[] { owner() },
        "get_Episodes" => (IReadOnlyList<IShokoEpisode>)episodes(), "GetStream" => new MemoryStream(Encoding.UTF8.GetBytes("0123456789")), _ => null });
IShokoSeries alpha = null!, beta = null!, gamma = null!;
IShokoEpisode e101 = null!, e102 = null!, e103 = null!, e150 = null!, e199 = null!, e310 = null!, e990 = null!;
var v20 = HubVideo(20, "Alpha Show - 02.mkv", () => alpha, () => new[] { e102 });
var v21 = HubVideo(21, "Zeta - 01.mkv", () => hubHiddenSeries!, () => new[] { e990 });
var v22 = HubVideo(22, "Gamma - 01.mkv", () => gamma, () => new[] { e310 });
foreach (var v in new[] { v20, v21, v22 }) hubVideos[v.LocalID] = v;
e101 = HubEpisode(101, "Beginnings", 1, EpisodeType.Episode, false, () => new[] { video }, () => alpha);
e102 = HubEpisode(102, "Second Step", 2, EpisodeType.Episode, false, () => new[] { v20 }, () => alpha);
e103 = HubEpisode(103, "Not Downloaded", 3, EpisodeType.Episode, false, () => Array.Empty<IVideo>(), () => alpha);
e150 = HubEpisode(150, "Two Part Special", 1, EpisodeType.Special, false, () => new[] { video, v20 }, () => alpha);
e199 = HubEpisode(199, "Hidden Episode", 4, EpisodeType.Episode, true, () => new[] { v20 }, () => alpha);
e310 = HubEpisode(310, "Gamma Start", 1, EpisodeType.Episode, false, () => new[] { v22 }, () => gamma);
e990 = HubEpisode(990, "Secret", 1, EpisodeType.Episode, false, () => new[] { v21 }, () => hubHiddenSeries!);
alpha = HubSeries(216, "Alpha Show", hubImage, () => new[] { e150, e103, e199, e102, e101 });
beta = HubSeries(300, "beta Story", null, () => Array.Empty<IShokoEpisode>());
gamma = HubSeries(301, "Gamma", null, () => new[] { e310 });
hubHiddenSeries = HubSeries(999, "Zeta", hubImage, () => new[] { e990 });
var hubAllSeries = new[] { gamma, hubHiddenSeries, alpha, beta };
var hubAllEpisodes = new[] { e101, e102, e103, e150, e199, e310, e990 };
var hubMetadata = Stub.Make<IMetadataService>((m, a) => m.Name switch {
    "GetAllShokoSeries" => hubAllSeries,
    "GetShokoSeriesByID" => hubAllSeries.FirstOrDefault(s => s.LocalID == (int)a![0]!),
    "GetShokoEpisodeByID" => hubAllEpisodes.FirstOrDefault(e => e.LocalID == (int)a![0]!),
    _ => null });
IVideoUserData HubProgress(IVideo file, double seconds, bool watched, DateTime updated)
    => Stub.Make<IVideoUserData>((m, _) => m.Name switch {
        "get_Video" => file, "get_VideoID" => file.LocalID, "get_ProgressPosition" => TimeSpan.FromSeconds(seconds),
        "get_IsWatched" => watched, "get_LastUpdatedAt" => updated, _ => null });
var hubNow = DateTime.UtcNow;
hubProgress.AddRange(new[] { HubProgress(v22, 50, false, hubNow.AddHours(-2)), HubProgress(video, 0, true, hubNow.AddMinutes(-5)),
    HubProgress(v21, 100, false, hubNow.AddMinutes(-30)), HubProgress(v20, 300, false, hubNow.AddHours(-1)) });
// TVCAST-001 contract v1: the cast agent and its settings are replaced by fakes, and every log line is captured.
var castAgent = new FakeCastAgent();
var castSettings = new FakeCastSettings();
var castStore = new FakeCastConfigurationStore(); // contract v1.5 (R23)
var capturedLogs = new CapturedLogs();
using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => {
    services.AddRouting(); services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(capturedLogs));
    services.AddSingleton(users); services.AddSingleton(videos); services.AddSingleton(userData);
    services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", _ => { });
    services.AddAuthorization(); Plugin.RegisterServices(services, null!);
    services.AddSingleton<ICastAgent>(castAgent); services.AddSingleton<ICastSettingsSource>(castSettings);
    services.AddSingleton<ICastConfigurationStore>(castStore);
    services.AddSingleton(hubMetadata); services.AddSingleton(hubSessions); // contract v2.3 (CR-12)
}).Configure(app => {
    app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); Plugin.RegisterServices(app, null!);
    app.Run(async c => { c.Response.ContentType = c.Request.Path.StartsWithSegments("/api") ? "application/json" : "text/html";
        await c.Response.WriteAsync(c.Request.Path.StartsWithSegments("/api") ? "{}" : "<html><head></head><body><div id=\"app-root\"></div></body></html>"); });
})).StartAsync();
var client = host.GetTestClient();
var prefix = Plugin.BasePath;
var response = await client.PostAsJsonAsync(prefix + "/launch", new { fileIds = new[] { 9 } });
Check(response.StatusCode == HttpStatusCode.Unauthorized, "anonymous launch denied");
client.DefaultRequestHeaders.Add("apikey", "test");
response = await client.PostAsJsonAsync(prefix + "/launch", new { fileIds = new[] { 999 } });
Check(response.StatusCode == HttpStatusCode.NotFound, "unknown file denied");
permitted = false;
response = await client.PostAsJsonAsync(prefix + "/launch", new { fileIds = new[] { 9 } });
Check(response.StatusCode == HttpStatusCode.NotFound, "restricted file denied");
permitted = true;
response = await client.PostAsJsonAsync(prefix + "/launch", new { fileIds = new[] { 9 } });
Check(response.IsSuccessStatusCode, "authenticated playback ticket issued");
var ticket = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString();
client.DefaultRequestHeaders.Remove("apikey");
response = await client.PostAsync(prefix + "/resolve/" + ticket, new StringContent(""));
var json = await response.Content.ReadFromJsonAsync<JsonElement>();
var streamPath = json.GetProperty("paths")[0].GetString();
var namedPath = json.GetProperty("namedPaths")[0].GetString();
var completionPath = json.GetProperty("completionPath").GetString();
Check(savedWatches.Count == 0, "opening an episode does not mark it watched");
Check((await client.GetAsync(completionPath + "/0")).StatusCode != HttpStatusCode.OK, "completion requires POST");
Check((await client.PostAsync(prefix + "/complete/" + streamPath!.Split('/').Last() + "/0", null)).StatusCode == HttpStatusCode.Gone, "stream token cannot change watched status");
Check((await client.PostAsync(completionPath + "/99", null)).StatusCode == HttpStatusCode.BadRequest, "out of range episode part rejected");
permitted = false;
Check((await client.PostAsync(completionPath + "/0", null)).StatusCode == HttpStatusCode.NotFound && savedWatches.Count == 0, "revoked access cannot mark watched");
permitted = true;
var completionReplies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsync(completionPath + "/0", null)));
Check(completionReplies.All(r => r.IsSuccessStatusCode) && savedWatches.SequenceEqual(new[] { (9, 7) }), "completion is idempotent and uses launching user's account");
var sessionStore = host.Services.GetRequiredService<CompletionSessions>();
var multi = prefix + "/complete/" + sessionStore.Issue(7, [9, 10]);
await client.PostAsync(multi + "/0", null);
Check(savedWatches.Count == 1, "multipart episode waits for all parts");
await client.PostAsync(multi + "/1", null);
Check(savedWatches.Skip(1).SequenceEqual(new[] { (9, 7), (10, 7) }), "multipart completion propagates watched status through Shoko service");
var expiring = new CompletionSessions(clock);
var expired = expiring.Issue(7, [9]); clock.Now = clock.Now.AddHours(13);
Check(expiring.Find(expired) is null, "watched write capability expires");
var progressToken = sessionStore.Issue(7, [9]);
var progressPath = prefix + "/progress/" + progressToken + "/0";
async Task<HttpResponseMessage> Report(string path, long sequence, double seconds, double duration = 100)
    => await client.PostAsJsonAsync(path, new { sequence, seconds, duration });
Check((await Report(progressPath, 1, 35)).IsSuccessStatusCode && bookmarks[(9, 7)] == 35 && savedWatches.Count == 3, "partial progress saved for launching account without watched change");
Check((await Report(progressPath, 2, 15)).IsSuccessStatusCode && bookmarks[(9, 7)] == 15, "seeking backwards updates resume bookmark");
var writesBefore = positionWrites;
await Report(progressPath, 1, 35); await Report(progressPath, 2, 15);
Check(bookmarks[(9, 7)] == 15 && positionWrites == writesBefore, "duplicate and out-of-order progress cannot overwrite newer bookmark");
Check((await Report(progressPath, 3, -1)).StatusCode == HttpStatusCode.BadRequest &&
    (await Report(progressPath, 3, 1010)).StatusCode == HttpStatusCode.BadRequest &&
    (await Report(progressPath, 3, 1, 0)).StatusCode == HttpStatusCode.BadRequest, "invalid progress rejected");
Check((await Report(prefix + "/progress/" + streamPath!.Split('/').Last() + "/0", 1, 10)).StatusCode == HttpStatusCode.Gone, "media token cannot write resume data");
Check((await Report(prefix + "/progress/" + progressToken + "/20", 1, 10)).StatusCode == HttpStatusCode.BadRequest, "progress part bounds checked");
permitted = false;
Check((await Report(progressPath, 3, 40)).StatusCode == HttpStatusCode.NotFound && bookmarks[(9, 7)] == 15, "revoked access cannot update bookmark");
permitted = true;
var newTicket = host.Services.GetRequiredService<PlaybackTokens>().IssueLaunch(7, [9]);
var reopened = await client.PostAsync(prefix + "/resolve/" + newTicket, null);
var resumeJson = await reopened.Content.ReadFromJsonAsync<JsonElement>();
Check(resumeJson.GetProperty("resumeSeconds")[0].GetDouble() == 15, "reopening returns saved resume seconds");
var reopenedProgress = resumeJson.GetProperty("progressPath").GetString() + "/0";
Check((await Report(progressPath, 4, 50)).StatusCode == HttpStatusCode.Conflict && bookmarks[(9, 7)] == 15, "older launch cannot overwrite newer session's bookmark");
await Report(reopenedProgress, 1, 90);
Check(bookmarks[(9, 7)] == 0 && savedWatches.Count == 4, "ninety percent clears bookmark and marks watched");
await Report(reopenedProgress, 2, 10);
Check(bookmarks[(9, 7)] == 0 && savedWatches.Count == 4, "late progress cannot recreate a completed bookmark");
var multipartProgress = prefix + "/progress/" + sessionStore.Issue(7, [9, 10]);
await Report(multipartProgress + "/0", 1, 90);
await Report(multipartProgress + "/1", 1, 20);
Check(bookmarks[(9, 7)] == 0 && bookmarks[(10, 7)] == 20 && savedWatches.Count == 4, "multipart files retain independent bookmarks without premature completion");
await Report(multipartProgress + "/1", 2, 90);
Check(bookmarks[(10, 7)] == 0 && savedWatches.Count == 6, "multipart completion clears every bookmark");
Check(namedPath == streamPath + "/" + Uri.EscapeDataString("[Group] Show - 01 日本語.mkv"), "stream URL preserves readable filename with Unicode");
Check(response.IsSuccessStatusCode && !json.ToString().Contains("apikey"), "resolve without sending permanent credentials to Windows");
Check((await client.PostAsync(prefix + "/resolve/" + ticket, new StringContent(""))).StatusCode == HttpStatusCode.Gone, "redeeming twice rejected over HTTP");
var range = new HttpRequestMessage(HttpMethod.Get, streamPath); range.Headers.Range = new(2, 5);
response = await client.SendAsync(range);
Check(response.StatusCode == HttpStatusCode.PartialContent && await response.Content.ReadAsStringAsync() == "2345", "media byte-range seeking works");
response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, streamPath));
Check(response.Content.Headers.ContentLength == 10 && (await response.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD returns size without media bytes");
var namedRange = new HttpRequestMessage(HttpMethod.Get, namedPath); namedRange.Headers.Range = new(2, 5);
response = await client.SendAsync(namedRange);
Check(response.StatusCode == HttpStatusCode.PartialContent && await response.Content.ReadAsStringAsync() == "2345", "named stream supports byte-range seeking");
response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, namedPath));
Check(response.Content.Headers.ContentLength == 10, "named stream supports HEAD");
var invalidPath = namedPath!.Replace(streamPath!.Split('/').Last(), new string('0', 64));
Check((await client.GetAsync(invalidPath)).StatusCode == HttpStatusCode.Gone, "filename alone cannot authorize playback");
var unsafeVideo = Stub.Make<IVideo>((m, _) => m.Name switch { "get_LocalID" => 9, "get_EarliestKnownName" => "C:\\library\\Show: 01\r\n%2F.mkv", _ => null });
Check(PlaybackEndpoints.DisplayFileName(unsafeVideo) == "Show_ 01___2F.mkv", "display names remove directories and unsafe characters");
permitted = false;
Check((await client.GetAsync(streamPath)).StatusCode == HttpStatusCode.NotFound, "permissions rechecked after launch");
Check((await client.GetAsync(namedPath)).StatusCode == HttpStatusCode.NotFound, "named streams recheck permissions");
var document = new HttpRequestMessage(HttpMethod.Get, "/webui/collection/series/216/episodes"); document.Headers.Accept.ParseAdd("text/html");
response = await client.SendAsync(document);
var html = await response.Content.ReadAsStringAsync();
Check(html.Contains("id=\"shoko-mpc-script\"") && Encoding.UTF8.GetByteCount(html) == response.Content.Headers.ContentLength, "Web UI injection and content length");
Check(await client.GetStringAsync("/api/test") == "{}", "API responses not modified");
Check((await client.GetStringAsync(prefix + "/dashboard")).Contains("Download Windows Setup"), "setup page served");
Check((await client.GetByteArrayAsync(prefix + "/Windows-Setup.zip")).Take(2).SequenceEqual(new byte[] { 80, 75 }), "Windows setup archive embedded");
// ---- TVCAST-001 acceptance contract v1 (plugin side). Implementation agents must not edit below this line. ----
var hexToken = new System.Text.RegularExpressions.Regex("[0-9a-f]{64}");
const string agentSecret = "agent-secret-for-tests-0123456789abcdef";
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
permitted = true; bookmarks[(9, 7)] = 15;
async Task<HttpResponseMessage> CastCall(HttpMethod method, object? body = null, bool signedIn = true)
{
    var message = new HttpRequestMessage(method, prefix + "/cast");
    if (body is not null) message.Content = JsonContent.Create(body);
    if (signedIn) message.Headers.Add("apikey", "test");
    return await client.SendAsync(message);
}
async Task<string?> ErrorOf(HttpResponseMessage reply) => (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

// R3: same authentication and validation as /launch; nothing reaches the agent on a rejected request.
Check((await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } }, signedIn: false)).StatusCode == HttpStatusCode.Unauthorized
    && (await CastCall(HttpMethod.Get, signedIn: false)).StatusCode == HttpStatusCode.Unauthorized
    && (await CastCall(HttpMethod.Delete, signedIn: false)).StatusCode == HttpStatusCode.Unauthorized, "cast-requires-auth");
response = await CastCall(HttpMethod.Post, new { fileIds = Array.Empty<int>() });
var seventeen = await CastCall(HttpMethod.Post, new { fileIds = Enumerable.Range(1, 17).ToArray() });
var negative = await CastCall(HttpMethod.Post, new { fileIds = new[] { -9 } });
Check(response.StatusCode == HttpStatusCode.BadRequest && seventeen.StatusCode == HttpStatusCode.BadRequest && negative.StatusCode == HttpStatusCode.BadRequest
    && await ErrorOf(response) == "Choose between one and sixteen files.", "cast-rejects-0-and-17-files");
var garbage = new HttpRequestMessage(HttpMethod.Post, prefix + "/cast") { Content = new StringContent("{not json", Encoding.UTF8, "application/json") };
garbage.Headers.Add("apikey", "test");
response = await client.SendAsync(garbage);
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "Invalid cast request.", "cast-rejects-invalid-json");
var oversized = new HttpRequestMessage(HttpMethod.Post, prefix + "/cast") { Content = new StringContent("{\"fileIds\":[9]," + new string(' ', 5000) + "}", Encoding.UTF8, "application/json") };
oversized.Headers.Add("apikey", "test");
Check((await client.SendAsync(oversized)).StatusCode == HttpStatusCode.RequestEntityTooLarge, "cast-rejects-body-over-4k");
permitted = false;
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } });
Check(response.StatusCode == HttpStatusCode.NotFound && await ErrorOf(response) == "This file is unavailable to your Shoko account.", "cast-rejects-hidden-series");
permitted = true;
Check((await CastCall(HttpMethod.Post, new { fileIds = new[] { 999 } })).StatusCode == HttpStatusCode.NotFound, "cast-rejects-unknown-file");
// R18: multi-part episodes are refused before the agent is contacted.
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9, 10 } });
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "Multi-part episodes can't play on the TV yet.", "cast-multipart-rejected");
// R4: an unconfigured plugin answers 503 without contacting the agent.
castSettings.Value = null;
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } });
Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && await ErrorOf(response) == "Set up TV casting in the plugin settings.", "cast-not-configured-503");
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
Check(castAgent.Started.Count == 0 && castAgent.StopCalls == 0 && castAgent.StatusCalls == 0, "cast-no-agent-call-on-reject");

// R4: a valid request sends LAN URLs with fresh capabilities and the saved resume position.
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } });
var castBody = await response.Content.ReadAsStringAsync();
Check(response.StatusCode == HttpStatusCode.Accepted && JsonDocument.Parse(castBody).RootElement.GetProperty("state").GetString() == "connecting", "cast-accepted-202-connecting");
Check(!hexToken.IsMatch(castBody) && !castBody.Contains(agentSecret) && !castBody.Contains("shoko-lan.test"), "cast-response-has-no-token");
var sent = castAgent.Started.Single();
const string lanPrefix = "http://shoko-lan.test:8111/api/plugin/ShokoMpc";
var mediaMatch = System.Text.RegularExpressions.Regex.Match(sent.MediaUrl, "^" + System.Text.RegularExpressions.Regex.Escape(lanPrefix) + "/stream/([0-9a-f]{64})/(.+)$");
var progressMatch = System.Text.RegularExpressions.Regex.Match(sent.ProgressUrl, "^" + System.Text.RegularExpressions.Regex.Escape(lanPrefix) + "/progress/([0-9a-f]{64})/0$");
var completeMatch = System.Text.RegularExpressions.Regex.Match(sent.CompleteUrl, "^" + System.Text.RegularExpressions.Regex.Escape(lanPrefix) + "/complete/([0-9a-f]{64})/0$");
Check(mediaMatch.Success && progressMatch.Success && completeMatch.Success && progressMatch.Groups[1].Value == completeMatch.Groups[1].Value
    && mediaMatch.Groups[1].Value != progressMatch.Groups[1].Value, "cast-sends-lan-url-and-resume: URL shapes");
Check(sent.StartSeconds == 15 && sent.Title == "[Group] Show - 01 日本語.mkv"
    && mediaMatch.Groups[2].Value == Uri.EscapeDataString("[Group] Show - 01 日本語.mkv"), "cast-sends-lan-url-and-resume: resume and title");
var castRange = new HttpRequestMessage(HttpMethod.Get, new Uri(sent.MediaUrl).AbsolutePath); castRange.Headers.Range = new(2, 5);
response = await client.SendAsync(castRange);
Check(response.StatusCode == HttpStatusCode.PartialContent && await response.Content.ReadAsStringAsync() == "2345", "cast media capability streams with byte ranges");
Check((await Report(new Uri(sent.ProgressUrl).AbsolutePath, 1, 40)).IsSuccessStatusCode && bookmarks[(9, 7)] == 40, "cast progress capability saves the bookmark");
Check((await client.PostAsync(new Uri(sent.CompleteUrl).AbsolutePath, null)).IsSuccessStatusCode, "cast completion capability accepted");

// R4 and R15: agent failures and status are reported in plain words.
castAgent.Failure = new CastAgentUnavailableException("connection refused");
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } });
var statusWhileDown = await CastCall(HttpMethod.Get);
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "The TV caster is not responding."
    && statusWhileDown.StatusCode == HttpStatusCode.BadGateway, "cast-agent-down-502");
castAgent.Failure = null;
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01", 12.5, null);
var status = await (await CastCall(HttpMethod.Get)).Content.ReadFromJsonAsync<JsonElement>();
Check(status.GetProperty("state").GetString() == "playing" && status.GetProperty("title").GetString() == "Show - 01"
    && status.GetProperty("positionSeconds").GetDouble() == 12.5, "cast-status-proxied");
castAgent.Status = new CastStatus(CastState.Error, null, null, "The TV didn't answer. Put it in screen-mirroring mode and try again.");
status = await (await CastCall(HttpMethod.Get)).Content.ReadFromJsonAsync<JsonElement>();
Check(status.GetProperty("state").GetString() == "error"
    && status.GetProperty("error").GetString() == "The TV didn't answer. Put it in screen-mirroring mode and try again.", "cast-status-error-text");
response = await CastCall(HttpMethod.Delete);
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.StopCalls == 1, "cast-stop-202");

// R12: the plugin's own log categories never contain capabilities or the agent secret.
var pluginLogs = capturedLogs.TextFor("ShokoMpc");
Check(!hexToken.IsMatch(pluginLogs) && !pluginLogs.Contains(agentSecret), "cast-logs-have-no-token");

// R4 and R11 (client side): CastAgentClient speaks I2 exactly and keeps the secret in the Authorization header.
var agentHandler = new RecordingHandler();
var agentClient = new CastAgentClient(new HttpClient(agentHandler), castSettings, TimeSpan.FromMilliseconds(300));
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{\"state\":\"connecting\"}", Encoding.UTF8, "application/json") };
var started = await agentClient.StartAsync(new CastRequest("http://m/1", "T", 15, "http://m/p", "http://m/c"), CancellationToken.None);
var startCall = agentHandler.Calls.Single();
var startJson = JsonDocument.Parse(startCall.Body).RootElement;
Check(startCall.Method == HttpMethod.Post && startCall.Uri == "http://cast-agent.test:17300/v1/cast" && startCall.Authorization == "Bearer " + agentSecret
    && started.State == CastState.Connecting, "agent-client-post-v1-cast");
Check(startJson.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "completeUrl", "mediaUrl", "progressUrl", "startSeconds", "title" })
    && startJson.GetProperty("mediaUrl").GetString() == "http://m/1" && startJson.GetProperty("startSeconds").GetDouble() == 15
    && !startCall.Body.Contains(agentSecret), "agent-client-body-fields");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"playing\",\"title\":\"T\",\"positionSeconds\":3}", Encoding.UTF8, "application/json") };
var polled = await agentClient.GetStatusAsync(CancellationToken.None);
Check(agentHandler.Calls.Last().Method == HttpMethod.Get && polled.State == CastState.Playing && polled.PositionSeconds == 3, "agent-client-get-status");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Accepted);
await agentClient.StopAsync(CancellationToken.None);
Check(agentHandler.Calls.Last().Method == HttpMethod.Delete && agentHandler.Calls.Last().Uri == "http://cast-agent.test:17300/v1/cast", "agent-client-delete");
async Task<bool> ThrowsUnavailable(Func<Task> call) { try { await call(); return false; } catch (CastAgentUnavailableException) { return true; } }
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
var on500 = await ThrowsUnavailable(() => agentClient.GetStatusAsync(CancellationToken.None));
agentHandler.Reply = _ => throw new HttpRequestException("refused");
var onRefused = await ThrowsUnavailable(() => agentClient.GetStatusAsync(CancellationToken.None));
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"dancing\"}", Encoding.UTF8, "application/json") };
var onUnknownState = await ThrowsUnavailable(() => agentClient.GetStatusAsync(CancellationToken.None));
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
var on401 = await ThrowsUnavailable(() => agentClient.StopAsync(CancellationToken.None));
Check(on500 && onRefused && onUnknownState && on401, "agent-client-failures-become-unavailable");
agentHandler.Delay = TimeSpan.FromSeconds(30);
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK);
var timer = System.Diagnostics.Stopwatch.StartNew();
var onTimeout = await ThrowsUnavailable(() => agentClient.GetStatusAsync(CancellationToken.None));
Check(onTimeout && timer.Elapsed < TimeSpan.FromSeconds(3), "agent-client-timeout");
Check(CastAgentClient.DefaultTimeout == TimeSpan.FromSeconds(5), "agent-client-default-timeout-5s");
var registrations = new ServiceCollection(); Plugin.RegisterServices(registrations, null!);
Check(registrations.Any(d => d.ServiceType == typeof(ICastAgent)) && registrations.Any(d => d.ServiceType == typeof(ICastSettingsSource)), "plugin-registers-cast-services");
document = new HttpRequestMessage(HttpMethod.Get, "/webui/collection/series/216/episodes"); document.Headers.Accept.ParseAdd("text/html");
Check((await (await client.SendAsync(document)).Content.ReadAsStringAsync()).Contains("id=\"shoko-mpc-script\""), "regression: Web UI injection unchanged");
// ---- TVCAST-001 contract v1.5 (R23, CR-8): TV casting settings on the plugin's own page. Implementation agents must not edit this section. ----
async Task<HttpResponseMessage> SettingsCall(HttpMethod method, object? body = null, bool signedIn = true)
{
    var message = new HttpRequestMessage(method, prefix + "/cast/settings");
    if (body is not null) message.Content = JsonContent.Create(body);
    if (signedIn) message.Headers.Add("apikey", "test");
    return await client.SendAsync(message);
}
const string savedSecret = "saved-agent-secret-0123456789abcdefghijklmnop";
castStore.Value = new Plugin.Configuration { AgentUrl = "http://cast-agent.test:17300/", AgentSecret = savedSecret, LanBaseUrl = "http://shoko-lan.test:8111" };
castStore.Saves = 0; isAdmin = true;

Check((await SettingsCall(HttpMethod.Get, signedIn: false)).StatusCode == HttpStatusCode.Unauthorized
    && (await SettingsCall(HttpMethod.Put, new { agentUrl = "http://a.test/", lanBaseUrl = "http://b.test/" }, signedIn: false)).StatusCode == HttpStatusCode.Unauthorized
    && castStore.Saves == 0, "settings-require-auth");

isAdmin = false;
var forbiddenGet = await SettingsCall(HttpMethod.Get);
var forbiddenPut = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://a.test/", lanBaseUrl = "http://b.test/", agentSecret = new string('x', 43) });
Check(forbiddenGet.StatusCode == HttpStatusCode.Forbidden && forbiddenPut.StatusCode == HttpStatusCode.Forbidden
    && await ErrorOf(forbiddenGet) == "Only Shoko administrators can change TV casting settings." && castStore.Saves == 0, "settings-admin-only");
isAdmin = true;

response = await SettingsCall(HttpMethod.Get);
var settingsText = await response.Content.ReadAsStringAsync();
json = JsonDocument.Parse(settingsText).RootElement;
Check(response.StatusCode == HttpStatusCode.OK && json.GetProperty("agentUrl").GetString() == "http://cast-agent.test:17300/"
    && json.GetProperty("lanBaseUrl").GetString() == "http://shoko-lan.test:8111" && json.GetProperty("secretSet").GetBoolean(), "settings-get-shows-urls");
Check(!settingsText.Contains(savedSecret) && !json.TryGetProperty("agentSecret", out _), "settings-get-never-returns-secret");

// An empty or missing secret keeps the saved one; URLs are trimmed.
var keepEmpty = await SettingsCall(HttpMethod.Put, new { agentUrl = " http://cast-agent-2.test:17300/ ", lanBaseUrl = "http://shoko-lan.test:8111/", agentSecret = "" });
var keepEmptyText = await keepEmpty.Content.ReadAsStringAsync();
var keepMissing = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent-2.test:17300/", lanBaseUrl = "http://shoko-lan.test:8111/" });
Check(keepEmpty.StatusCode == HttpStatusCode.OK && keepMissing.StatusCode == HttpStatusCode.OK && castStore.Saves == 2
    && castStore.Value.AgentUrl == "http://cast-agent-2.test:17300/" && castStore.Value.LanBaseUrl == "http://shoko-lan.test:8111/"
    && castStore.Value.AgentSecret == savedSecret && JsonDocument.Parse(keepEmptyText).RootElement.GetProperty("secretSet").GetBoolean()
    && !keepEmptyText.Contains(savedSecret), "settings-put-keeps-secret-when-empty");

const string newSecret = "new-agent-secret_0123456789~ABCDEFGHIJ+/=";
response = await SettingsCall(HttpMethod.Put, new { agentUrl = "https://cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111", agentSecret = newSecret });
var replacedText = await response.Content.ReadAsStringAsync();
Check(response.StatusCode == HttpStatusCode.OK && castStore.Saves == 3 && castStore.Value.AgentSecret == newSecret
    && castStore.Value.AgentUrl == "https://cast-agent.test/" && castStore.Value.LanBaseUrl == "http://shoko-lan.test:8111"
    && !replacedText.Contains(newSecret), "settings-put-replaces-secret");

var savesBefore = castStore.Saves;
var before = (castStore.Value.AgentUrl, castStore.Value.AgentSecret, castStore.Value.LanBaseUrl);
var badAgent = await SettingsCall(HttpMethod.Put, new { agentUrl = "ftp://cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111" });
var badAgentQuery = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent.test/?x=1", lanBaseUrl = "http://shoko-lan.test:8111" });
var badAgentUser = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://user:pw@cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111" });
var badLan = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent.test/", lanBaseUrl = "shoko-lan.test" });
var badSecretChars = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111", agentSecret = new string('a', 40) + " $" });
var shortSecret = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111", agentSecret = new string('a', 31) });
var notJson = new HttpRequestMessage(HttpMethod.Put, prefix + "/cast/settings") { Content = new StringContent("{", Encoding.UTF8, "application/json") };
notJson.Headers.Add("apikey", "test");
var badJson = await client.SendAsync(notJson);
Check(badAgent.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(badAgent) == "Enter a valid agent URL starting with http:// or https://."
    && badAgentQuery.StatusCode == HttpStatusCode.BadRequest && badAgentUser.StatusCode == HttpStatusCode.BadRequest, "settings-reject-bad-agent-url");
Check(badLan.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(badLan) == "Enter a valid LAN base URL starting with http:// or https://.", "settings-reject-bad-lan-url");
Check(badSecretChars.StatusCode == HttpStatusCode.BadRequest && shortSecret.StatusCode == HttpStatusCode.BadRequest
    && await ErrorOf(shortSecret) == "The agent secret must be at least 32 characters: letters, digits or - . _ ~ + / =.", "settings-reject-bad-secret");
Check(badJson.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(badJson) == "Invalid settings.", "settings-reject-invalid-json");
Check(castStore.Saves == savesBefore && (castStore.Value.AgentUrl, castStore.Value.AgentSecret, castStore.Value.LanBaseUrl) == before, "settings-rejections-save-nothing");

castStore.Value = new Plugin.Configuration();
var savesEmpty = castStore.Saves;
response = await SettingsCall(HttpMethod.Get);
json = await response.Content.ReadFromJsonAsync<JsonElement>();
Check(response.StatusCode == HttpStatusCode.OK && json.GetProperty("agentUrl").GetString() == "" && json.GetProperty("lanBaseUrl").GetString() == ""
    && !json.GetProperty("secretSet").GetBoolean(), "settings-get-empty-configuration");
var noSecret = await SettingsCall(HttpMethod.Put, new { agentUrl = "http://cast-agent.test/", lanBaseUrl = "http://shoko-lan.test:8111" });
Check(noSecret.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(noSecret) == "Enter the agent secret." && castStore.Saves == savesEmpty, "settings-first-save-needs-secret");
Check(!capturedLogs.TextFor("").Contains(savedSecret) && !capturedLogs.TextFor("").Contains(newSecret), "settings-secret-never-logged");
Check(registrations.Any(d => d.ServiceType == typeof(ICastConfigurationStore)), "plugin-registers-settings-store");
// ---- TVCAST-001 contract v2.1 (CR-11 stage 3, R29): cast targets in the plugin. Implementation agents must not edit this section. ----
const string kontorId = "cast:uuid:00000000-0000-4000-8000-000000000001";
const string samsungId = "dlna:uuid:0f4c3a2e-1b2c-4d5e-8f90-aabbccddeeff";
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
castAgent.Failure = null; permitted = true;
castAgent.Targets = new[] { new CastTarget("miracast", "Wi-Fi Direct display", "miracast", true),
    new CastTarget(kontorId, "Office streamer", "cast", true), new CastTarget(samsungId, "Living room TV", "dlna", false) };
async Task<HttpResponseMessage> TargetsCall(bool signedIn = true)
{
    var message = new HttpRequestMessage(HttpMethod.Get, prefix + "/cast/targets");
    if (signedIn) message.Headers.Add("apikey", "test");
    return await client.SendAsync(message);
}

Check((await TargetsCall(signedIn: false)).StatusCode == HttpStatusCode.Unauthorized, "targets-require-auth");
response = await TargetsCall();
var targetsText = await response.Content.ReadAsStringAsync();
var targetsJson = JsonDocument.Parse(targetsText).RootElement;
Check(response.StatusCode == HttpStatusCode.OK && targetsJson.GetArrayLength() == 3
    && targetsJson[1].GetProperty("id").GetString() == kontorId && targetsJson[1].GetProperty("name").GetString() == "Office streamer"
    && targetsJson[1].GetProperty("kind").GetString() == "cast" && targetsJson[1].GetProperty("available").GetBoolean()
    && !targetsJson[2].GetProperty("available").GetBoolean() && !targetsText.Contains(agentSecret), "targets-listed");
castSettings.Value = null;
response = await TargetsCall();
Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && await ErrorOf(response) == "Set up TV casting in the plugin settings.", "targets-need-setup");
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
castAgent.Failure = new CastAgentUnavailableException("down");
response = await TargetsCall();
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "The TV caster is not responding.", "targets-agent-down-502");
castAgent.Failure = null;

castAgent.Started.Clear();
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 }, targetId = kontorId });
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.Started.Single().Target == kontorId, "cast-passes-target");
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 } });
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.Started.Last().Target is null, "cast-without-target");
var startedBefore = castAgent.Started.Count;
var badTargets = new object[] { "../../etc", "cast:uuid:" + new string('x', 100), "", 7, "miracast:extra" };
var allRejected = true;
foreach (var bad in badTargets)
{
    var reply = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 }, targetId = bad });
    allRejected &= reply.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(reply) == "Invalid cast request.";
}
Check(allRejected && castAgent.Started.Count == startedBefore, "cast-rejects-bad-target");
castAgent.Failure = new CastTargetRejectedException("Unknown cast target.");
response = await CastCall(HttpMethod.Post, new { fileIds = new[] { 9 }, targetId = kontorId });
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "Unknown cast target.", "cast-relays-target-rejection");
castAgent.Failure = null;
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 30, null, kontorId);
response = await CastCall(HttpMethod.Get);
Check((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("target").GetString() == kontorId, "cast-status-has-target");
castAgent.Status = new CastStatus(CastState.Idle, null, null, null);

agentHandler.Delay = TimeSpan.Zero;
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
    "[{\"id\":\"miracast\",\"name\":\"Wi-Fi Direct display\",\"kind\":\"miracast\",\"available\":true}," +
    "{\"id\":\"" + kontorId + "\",\"name\":\"Office streamer\",\"kind\":\"cast\",\"available\":true}," +
    "{\"id\":\"evil\",\"name\":\"Evil\",\"kind\":\"cast\",\"available\":true}," +
    "{\"id\":\"" + samsungId + "\",\"name\":\"" + new string('N', 65) + "\",\"kind\":\"dlna\",\"available\":false}," +
    "{\"id\":\"" + samsungId + "\",\"name\":\"Living room TV\",\"kind\":\"toaster\",\"available\":false}]",
    Encoding.UTF8, "application/json") };
var listed = await agentClient.GetTargetsAsync(CancellationToken.None);
Check(agentHandler.Calls.Last().Method == HttpMethod.Get && agentHandler.Calls.Last().Uri == "http://cast-agent.test:17300/v1/targets"
    && agentHandler.Calls.Last().Authorization == "Bearer " + agentSecret
    && listed.Select(t => t.Id).SequenceEqual(new[] { "miracast", kontorId }), "agent-client-targets");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{\"state\":\"connecting\"}", Encoding.UTF8, "application/json") };
await agentClient.StartAsync(new CastRequest("http://m/1", "T", 15, "http://m/p", "http://m/c", kontorId), CancellationToken.None);
Check(JsonDocument.Parse(agentHandler.Calls.Last().Body).RootElement.GetProperty("target").GetString() == kontorId, "agent-client-sends-target");
async Task<Exception?> StartFailure(string body)
{
    agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    try { await agentClient.StartAsync(new CastRequest("http://m/1", "T", 15, "http://m/p", "http://m/c", kontorId), CancellationToken.None); return null; }
    catch (Exception error) { return error; }
}
var unknownTarget = await StartFailure("{\"error\":\"Unknown cast target.\"}");
var unsupported = await StartFailure("{\"error\":\"This TV type isn't supported yet.\"}");
var otherError = await StartFailure("{\"error\":\"Invalid cast request.\"}");
Check(unknownTarget is CastTargetRejectedException { Message: "Unknown cast target." }
    && unsupported is CastTargetRejectedException { Message: "This TV type isn't supported yet." }
    && otherError is CastAgentUnavailableException, "agent-client-target-rejection");
Check(CastAgentClient.TargetsTimeout == TimeSpan.FromSeconds(10), "agent-client-targets-timeout-10s");
document = new HttpRequestMessage(HttpMethod.Get, prefix + "/cast/targets");
Check((await client.SendAsync(document)).StatusCode == HttpStatusCode.Unauthorized, "targets-route-registered-with-auth");
// ---- TVCAST-001 contract v2.3 (CR-12 stage 2, R32-R36): the Hub page in the plugin. Implementation agents must not edit this section. ----
const string hubId = "hub:uuid:00000000-0000-4000-8000-000000000002";
const string otherHubId = "hub:uuid:00000000-0000-4000-8000-000000000003";
const string expiredText = "This link has expired. Say \"Hey Google, anime\" again.";
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
castAgent.Failure = null; castAgent.PageFailure = null; permitted = true; castAgent.Pages.Clear();
castAgent.Targets = new[] { new CastTarget("miracast", "Wi-Fi Direct display", "miracast", true),
    new CastTarget(otherHubId, "Hall display", "hub", false), new CastTarget(kontorId, "Office streamer", "cast", true),
    new CastTarget(hubId, "Kitchen display", "hub", true), new CastTarget(samsungId, "Living room TV", "dlna", false) };
async Task<HttpResponseMessage> HubCall(HttpMethod method, string path, object? body = null, string? token = null, bool signedIn = false)
{
    var message = new HttpRequestMessage(method, prefix + "/hub/" + path);
    if (body is not null) message.Content = JsonContent.Create(body);
    if (token is not null) message.Headers.Add("X-Hub-Token", token);
    if (signedIn) message.Headers.Add("apikey", "test");
    return await client.SendAsync(message);
}
async Task<JsonElement> JsonOf(HttpResponseMessage reply) => await reply.Content.ReadFromJsonAsync<JsonElement>();
var codePattern = new System.Text.RegularExpressions.Regex(@"\Ahttp://shoko-lan\.test:8111/api/plugin/ShokoMpc/hub/\?code=([0-9a-f]{32})\z");

// R32: hubs are control screens; the TV lists leave them out.
var castTargetsJson = await JsonOf(await TargetsCall());
Check(castTargetsJson.EnumerateArray().Select(t => t.GetProperty("id").GetString()).SequenceEqual(new[] { "miracast", kontorId, samsungId }), "hub-not-in-cast-targets");

// R33: opening the Shoko screen.
Check((await HubCall(HttpMethod.Post, "open")).StatusCode == HttpStatusCode.Unauthorized && castAgent.Pages.Count == 0, "hub-open-requires-auth");
castSettings.Value = null;
response = await HubCall(HttpMethod.Post, "open", signedIn: true);
Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && await ErrorOf(response) == "Set up TV casting in the plugin settings.", "hub-open-needs-setup");
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
response = await HubCall(HttpMethod.Post, "open", signedIn: true);
var openText = await response.Content.ReadAsStringAsync();
var page1 = castAgent.Pages.Single();
var code1 = codePattern.Match(page1.Url.AbsoluteUri);
Check(response.StatusCode == HttpStatusCode.OK && JsonDocument.Parse(openText).RootElement.GetProperty("state").GetString() == "sent"
    && page1.TargetId == hubId && code1.Success && !openText.Contains(code1.Groups[1].Value), "hub-open-sends-page-to-first-available-hub");
response = await HubCall(HttpMethod.Post, "open", new { hubId = otherHubId }, signedIn: true);
Check(response.StatusCode == HttpStatusCode.OK && castAgent.Pages.Last().TargetId == otherHubId, "hub-open-chosen-hub");
var pagesBefore = castAgent.Pages.Count;
var badHubs = new object[] { kontorId, "miracast", "hub:../x", 5 };
var badHubsRejected = true;
foreach (var bad in badHubs)
{
    var reply = await HubCall(HttpMethod.Post, "open", new { hubId = bad }, signedIn: true);
    badHubsRejected &= reply.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(reply) == "Invalid hub request.";
}
Check(badHubsRejected && castAgent.Pages.Count == pagesBefore, "hub-open-rejects-non-hub-ids");
var savedTargets = castAgent.Targets;
castAgent.Targets = savedTargets.Where(t => t.Kind != "hub").ToArray();
response = await HubCall(HttpMethod.Post, "open", signedIn: true);
Check(response.StatusCode == HttpStatusCode.NotFound && await ErrorOf(response) == "No Nest Hub was found." && castAgent.Pages.Count == pagesBefore, "hub-open-without-hub");
castAgent.Targets = savedTargets.Where(t => t.Id != hubId).ToArray();
await HubCall(HttpMethod.Post, "open", signedIn: true);
Check(castAgent.Pages.Last().TargetId == otherHubId, "hub-open-falls-back-to-asleep-hub");
castAgent.Targets = savedTargets;
castAgent.PageFailure = new HubUnreachableException("Couldn't reach the Hub.");
response = await HubCall(HttpMethod.Post, "open", signedIn: true);
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "Couldn't reach the Hub.", "hub-open-unreachable-502");
castAgent.PageFailure = new CastAgentUnavailableException("down");
response = await HubCall(HttpMethod.Post, "open", signedIn: true);
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "The TV caster is not responding.", "hub-open-agent-down-502");
castAgent.PageFailure = new CastTargetRejectedException("Unknown cast target.");
response = await HubCall(HttpMethod.Post, "open", new { hubId = otherHubId }, signedIn: true);
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "Unknown cast target.", "hub-open-relays-rejection");
castAgent.PageFailure = null;

// R33 and R36: one-time codes become Hub session tokens.
castAgent.Pages.Clear();
await HubCall(HttpMethod.Post, "open", signedIn: true);
var code = codePattern.Match(castAgent.Pages.Single().Url.AbsoluteUri).Groups[1].Value;
response = await HubCall(HttpMethod.Post, "session", new { code });
var sessionText = await response.Content.ReadAsStringAsync();
var hubToken = JsonDocument.Parse(sessionText).RootElement.GetProperty("token").GetString()!;
Check(response.StatusCode == HttpStatusCode.OK && System.Text.RegularExpressions.Regex.IsMatch(hubToken, @"\A[0-9a-f]{64}\z"), "hub-session-from-code");
response = await HubCall(HttpMethod.Post, "session", new { code });
Check(response.StatusCode == HttpStatusCode.Gone && await ErrorOf(response) == expiredText, "hub-code-single-use");
castAgent.Pages.Clear();
await HubCall(HttpMethod.Post, "open", signedIn: true);
var lateCode = codePattern.Match(castAgent.Pages.Single().Url.AbsoluteUri).Groups[1].Value;
hubClock.Now = hubClock.Now.AddSeconds(61);
response = await HubCall(HttpMethod.Post, "session", new { code = lateCode });
Check(response.StatusCode == HttpStatusCode.Gone && await ErrorOf(response) == expiredText, "hub-code-expires-after-60s");
var malformedCodes = new object[] { "../../etc", new string('g', 32), 7, "" };
var malformedRejected = true;
foreach (var bad in malformedCodes) malformedRejected &= (await HubCall(HttpMethod.Post, "session", new { code = bad })).StatusCode is HttpStatusCode.Gone or HttpStatusCode.BadRequest;
var notJsonSession = new HttpRequestMessage(HttpMethod.Post, prefix + "/hub/session") { Content = new StringContent("{", Encoding.UTF8, "application/json") };
Check(malformedRejected && (await client.SendAsync(notJsonSession)).StatusCode == HttpStatusCode.BadRequest, "hub-session-rejects-bad-codes");
Check((await HubCall(HttpMethod.Get, "continue")).StatusCode == HttpStatusCode.Unauthorized
    && (await HubCall(HttpMethod.Get, "continue", token: new string('a', 64))).StatusCode == HttpStatusCode.Unauthorized
    && await ErrorOf(await HubCall(HttpMethod.Get, "continue", token: new string('a', 64))) == expiredText, "hub-data-needs-token");
Check((await HubCall(HttpMethod.Get, "continue", signedIn: true)).StatusCode == HttpStatusCode.Unauthorized, "hub-data-ignores-shoko-key");
// A fresh session for the data checks (the one above was minted before the clock moved; it is still valid while used).
castAgent.Pages.Clear();
await HubCall(HttpMethod.Post, "open", signedIn: true);
var token = (await JsonOf(await HubCall(HttpMethod.Post, "session", new { code = codePattern.Match(castAgent.Pages.Single().Url.AbsoluteUri).Groups[1].Value }))).GetProperty("token").GetString()!;
Check((await HubCall(HttpMethod.Get, "continue", token: hubToken)).StatusCode == HttpStatusCode.Unauthorized, "hub-next-open-ends-older-sessions");

// R34: browsing data for the signed-in user, with permissions applied.
bookmarks[(20, 7)] = 300; bookmarks[(9, 7)] = 0;
var cont = await JsonOf(await HubCall(HttpMethod.Get, "continue", token: token));
Check(cont.GetArrayLength() == 2 && cont[0].GetProperty("episodeId").GetInt32() == 102 && cont[0].GetProperty("seriesId").GetInt32() == 216
    && cont[0].GetProperty("seriesTitle").GetString() == "Alpha Show" && cont[0].GetProperty("episodeTitle").GetString() == "Second Step"
    && cont[0].GetProperty("number").GetInt32() == 2 && cont[0].GetProperty("positionSeconds").GetDouble() == 300
    && cont[1].GetProperty("episodeId").GetInt32() == 310, "hub-continue-watching-newest-first-without-hidden-or-watched");
var page = await JsonOf(await HubCall(HttpMethod.Get, "series?offset=0&limit=2", token: token));
Check(page.GetProperty("total").GetInt32() == 3 && page.GetProperty("offset").GetInt32() == 0
    && page.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("title").GetString()).SequenceEqual(new[] { "Alpha Show", "beta Story" })
    && page.GetProperty("items")[0].GetProperty("id").GetInt32() == 216 && page.GetProperty("items")[0].GetProperty("poster").GetBoolean()
    && !page.GetProperty("items")[1].GetProperty("poster").GetBoolean(), "hub-series-sorted-paged-without-hidden");
page = await JsonOf(await HubCall(HttpMethod.Get, "series?offset=2&limit=2", token: token));
Check(page.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetInt32()).SequenceEqual(new[] { 301 }), "hub-series-second-page");
page = await JsonOf(await HubCall(HttpMethod.Get, "series", token: token));
Check(page.GetProperty("items").GetArrayLength() == 3, "hub-series-default-page");
var badPaging = new[] { "series?offset=-1", "series?limit=0", "series?limit=101", "series?offset=x" };
var badPagingRejected = true;
foreach (var bad in badPaging) badPagingRejected &= (await HubCall(HttpMethod.Get, bad, token: token)).StatusCode == HttpStatusCode.BadRequest;
Check(badPagingRejected, "hub-series-rejects-bad-paging");
var detail = await JsonOf(await HubCall(HttpMethod.Get, "series/216", token: token));
var episodes = detail.GetProperty("episodes").EnumerateArray().ToArray();
Check(detail.GetProperty("title").GetString() == "Alpha Show" && detail.GetProperty("poster").GetBoolean()
    && episodes.Select(e => e.GetProperty("id").GetInt32()).SequenceEqual(new[] { 101, 102, 103, 150 })
    && episodes[0].GetProperty("watched").GetBoolean() && !episodes[1].GetProperty("watched").GetBoolean()
    && episodes[1].GetProperty("positionSeconds").GetDouble() == 300 && episodes[1].GetProperty("title").GetString() == "Second Step"
    && episodes[1].GetProperty("number").GetInt32() == 2 && episodes[1].GetProperty("type").GetString() == "episode"
    && episodes[3].GetProperty("type").GetString() == "special"
    && episodes[1].GetProperty("playable").GetBoolean() && !episodes[2].GetProperty("playable").GetBoolean()
    && detail.GetProperty("nextEpisodeId").GetInt32() == 102, "hub-series-episodes-in-order-with-marks");
response = await HubCall(HttpMethod.Get, "series/999", token: token);
Check(response.StatusCode == HttpStatusCode.NotFound && await ErrorOf(response) == "This series is unavailable."
    && (await HubCall(HttpMethod.Get, "series/12345", token: token)).StatusCode == HttpStatusCode.NotFound, "hub-series-hidden-or-unknown-404");
response = await HubCall(HttpMethod.Get, "poster/216", token: token);
Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "image/jpeg"
    && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(poster), "hub-poster");
Check((await HubCall(HttpMethod.Get, "poster/300", token: token)).StatusCode == HttpStatusCode.NotFound
    && (await HubCall(HttpMethod.Get, "poster/999", token: token)).StatusCode == HttpStatusCode.NotFound
    && (await HubCall(HttpMethod.Get, "poster/216")).StatusCode == HttpStatusCode.Unauthorized, "hub-poster-missing-hidden-or-anonymous");
var hubTargets = await JsonOf(await HubCall(HttpMethod.Get, "targets", token: token));
Check(hubTargets.EnumerateArray().Select(t => t.GetProperty("id").GetString()).SequenceEqual(new[] { "miracast", kontorId, samsungId })
    && hubTargets[1].GetProperty("name").GetString() == "Office streamer" && !hubTargets[2].GetProperty("available").GetBoolean(), "hub-targets-without-hubs");

// R35: casting from the Hub uses the normal cast path for the session's user.
castAgent.Started.Clear(); bookmarks[(9, 7)] = 15;
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 101, targetId = kontorId }, token: token);
var hubCast = castAgent.Started.SingleOrDefault();
Check(response.StatusCode == HttpStatusCode.Accepted && (await JsonOf(response)).GetProperty("state").GetString() == "connecting"
    && hubCast is not null && hubCast.Target == kontorId && hubCast.StartSeconds == 15 && hubCast.Title == "[Group] Show - 01 日本語.mkv"
    && System.Text.RegularExpressions.Regex.IsMatch(hubCast.MediaUrl, "^" + System.Text.RegularExpressions.Regex.Escape(lanPrefix) + "/stream/[0-9a-f]{64}/")
    && System.Text.RegularExpressions.Regex.IsMatch(hubCast.ProgressUrl, "^" + System.Text.RegularExpressions.Regex.Escape(lanPrefix) + "/progress/[0-9a-f]{64}/0$"), "hub-cast-starts-normal-cast");
Check((await Report(new Uri(hubCast!.ProgressUrl).AbsolutePath, 1, 42)).IsSuccessStatusCode && bookmarks[(9, 7)] == 42, "hub-cast-progress-saved-for-user");
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 101, targetId = "miracast" }, token: token);
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.Started.Last().Target == "miracast", "hub-cast-to-miracast");
var startedCount = castAgent.Started.Count;
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 103, targetId = kontorId }, token: token);
var noFile = response.StatusCode == HttpStatusCode.NotFound && await ErrorOf(response) == "This episode has no file to play.";
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 150, targetId = kontorId }, token: token);
var multiPart = response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "Multi-part episodes can't play on the TV yet.";
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 990, targetId = kontorId }, token: token);
var hiddenEpisode = response.StatusCode == HttpStatusCode.NotFound && await ErrorOf(response) == "This episode is unavailable.";
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 199, targetId = kontorId }, token: token);
var hiddenFlag = response.StatusCode == HttpStatusCode.NotFound;
Check(noFile && multiPart && hiddenEpisode && hiddenFlag && castAgent.Started.Count == startedCount, "hub-cast-refuses-missing-multipart-or-hidden");
var badCasts = new object[] { new { episodeId = 101, targetId = hubId }, new { episodeId = 101, targetId = "../x" }, new { episodeId = 101 },
    new { episodeId = -1, targetId = kontorId }, new { targetId = kontorId } };
var badCastsRejected = true;
foreach (var bad in badCasts)
{
    var reply = await HubCall(HttpMethod.Post, "cast", bad, token: token);
    badCastsRejected &= reply.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(reply) == "Invalid hub request.";
}
Check(badCastsRejected && castAgent.Started.Count == startedCount, "hub-cast-rejects-bad-requests");
Check((await HubCall(HttpMethod.Post, "cast", new { episodeId = 101, targetId = kontorId })).StatusCode == HttpStatusCode.Unauthorized
    && castAgent.Started.Count == startedCount, "hub-cast-needs-token");
castAgent.Failure = new CastTargetRejectedException("This TV type isn't supported yet.");
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 101, targetId = samsungId }, token: token);
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "This TV type isn't supported yet.", "hub-cast-relays-rejection");
castAgent.Failure = new CastAgentUnavailableException("down");
response = await HubCall(HttpMethod.Post, "cast", new { episodeId = 101, targetId = kontorId }, token: token);
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "The TV caster is not responding.", "hub-cast-agent-down-502");
castAgent.Failure = null;
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 61, null, kontorId);
var hubStatus = await JsonOf(await HubCall(HttpMethod.Get, "cast", token: token));
Check(hubStatus.GetProperty("state").GetString() == "playing" && hubStatus.GetProperty("positionSeconds").GetDouble() == 61
    && hubStatus.GetProperty("target").GetString() == kontorId && hubStatus.GetProperty("title").GetString() == "Show - 01.mkv", "hub-cast-status");
var stopsBefore = castAgent.StopCalls;
response = await HubCall(HttpMethod.Delete, "cast", token: token);
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.StopCalls == stopsBefore + 1
    && (await HubCall(HttpMethod.Delete, "cast")).StatusCode == HttpStatusCode.Unauthorized && castAgent.StopCalls == stopsBefore + 1, "hub-cast-stop");
castAgent.Status = new CastStatus(CastState.Idle, null, null, null);

// R36: sessions slide for 4 hours without use, and nothing secret reaches the logs.
hubClock.Now = hubClock.Now.AddHours(3);
Check((await HubCall(HttpMethod.Get, "continue", token: token)).StatusCode == HttpStatusCode.OK, "hub-session-kept-while-used");
hubClock.Now = hubClock.Now.AddHours(4).AddSeconds(1);
response = await HubCall(HttpMethod.Get, "continue", token: token);
Check(response.StatusCode == HttpStatusCode.Unauthorized && await ErrorOf(response) == expiredText, "hub-session-expires-after-4h-idle");
var allLogs = capturedLogs.TextFor("");
Check(!allLogs.Contains(code) && !allLogs.Contains(token) && !allLogs.Contains(hubToken) && !capturedLogs.TextFor("ShokoMpc").Contains(agentSecret), "hub-logs-have-no-codes-or-tokens");

// The page itself (R34) and its script are served without sign-in and carry no data.
response = await client.GetAsync(prefix + "/hub/");
var hubHtml = await response.Content.ReadAsStringAsync();
Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/html"
    && hubHtml.Contains("id=\"hub\"") && hubHtml.Contains("hub.js") && response.Headers.CacheControl?.NoStore == true, "hub-page-served");
response = await client.GetAsync(prefix + "/hub/hub.js");
Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/javascript", "hub-script-served");

// Client side: the agent's page endpoint and hub entries.
agentHandler.Delay = TimeSpan.Zero;
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"sent\"}", Encoding.UTF8, "application/json") };
var pageUrl = new Uri("http://shoko-lan.test:8111/api/plugin/ShokoMpc/hub/?code=" + new string('c', 32));
await agentClient.OpenPageAsync(hubId, pageUrl, CancellationToken.None);
var pageCall = agentHandler.Calls.Last();
var pageJson = JsonDocument.Parse(pageCall.Body).RootElement;
Check(pageCall.Method == HttpMethod.Post && pageCall.Uri == "http://cast-agent.test:17300/v1/page" && pageCall.Authorization == "Bearer " + agentSecret
    && pageJson.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "target", "url" })
    && pageJson.GetProperty("target").GetString() == hubId && pageJson.GetProperty("url").GetString() == pageUrl.AbsoluteUri, "agent-client-open-page");
async Task<Exception?> PageFailure(HttpStatusCode status, string body)
{
    agentHandler.Reply = _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    try { await agentClient.OpenPageAsync(hubId, pageUrl, CancellationToken.None); return null; }
    catch (Exception error) { return error; }
}
var notScreen = await PageFailure(HttpStatusCode.BadRequest, "{\"error\":\"This device isn't a control screen.\"}");
var unknownHub = await PageFailure(HttpStatusCode.BadRequest, "{\"error\":\"Unknown cast target.\"}");
var unreachable = await PageFailure(HttpStatusCode.BadGateway, "{\"error\":\"Couldn't reach the Hub.\"}");
var agentError = await PageFailure(HttpStatusCode.InternalServerError, "{}");
Check(notScreen is CastTargetRejectedException { Message: "This device isn't a control screen." }
    && unknownHub is CastTargetRejectedException { Message: "Unknown cast target." }
    && unreachable is HubUnreachableException && agentError is CastAgentUnavailableException, "agent-client-page-failures");
Check(CastAgentClient.PageTimeout == TimeSpan.FromSeconds(25), "agent-client-page-timeout-25s");
var controlScreen = await StartFailure("{\"error\":\"This device is a control screen.\"}");
Check(controlScreen is CastTargetRejectedException { Message: "This device is a control screen." }, "agent-client-relays-control-screen");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
    "[{\"id\":\"miracast\",\"name\":\"Wi-Fi Direct display\",\"kind\":\"miracast\",\"available\":true}," +
    "{\"id\":\"" + hubId + "\",\"name\":\"Kitchen display\",\"kind\":\"hub\",\"available\":true}," +
    "{\"id\":\"hub:uuid:bad\",\"name\":\"Bad\",\"kind\":\"hub\",\"available\":true}," +
    "{\"id\":\"" + kontorId + "\",\"name\":\"Kitchen display\",\"kind\":\"hub\",\"available\":true}]", Encoding.UTF8, "application/json") };
listed = await agentClient.GetTargetsAsync(CancellationToken.None);
Check(listed.Select(t => (t.Id, t.Kind)).SequenceEqual(new[] { ("miracast", "miracast"), (hubId, "hub") }), "agent-client-keeps-hub-entries");
Check(registrations.Any(d => d.ServiceType == typeof(HubSessions)), "plugin-registers-hub-sessions");
// ---- TVCAST-001 contract v2.5 (CR-14 stage 2, R43): playback controls from the Hub. Implementation agents must not edit this section. ----
castAgent.Failure = null; castAgent.ControlFailure = null; castAgent.Controls.Clear();
castSettings.Value = new CastSettings(new Uri("http://cast-agent.test:17300/"), agentSecret, new Uri("http://shoko-lan.test:8111/"));
castAgent.Pages.Clear();
await HubCall(HttpMethod.Post, "open", signedIn: true);
var controlToken = (await JsonOf(await HubCall(HttpMethod.Post, "session", new { code = codePattern.Match(castAgent.Pages.Single().Url.AbsoluteUri).Groups[1].Value }))).GetProperty("token").GetString()!;
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 61, null, kontorId, Paused: false, DurationSeconds: 1420);
var playingStatus = await JsonOf(await HubCall(HttpMethod.Get, "cast", token: controlToken));
Check(playingStatus.GetProperty("paused").GetBoolean() == false && playingStatus.GetProperty("durationSeconds").GetDouble() == 1420
    && playingStatus.GetProperty("positionSeconds").GetDouble() == 61, "hub-status-has-paused-and-duration");
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 61, null, kontorId);
var olderAgent = await JsonOf(await HubCall(HttpMethod.Get, "cast", token: controlToken));
Check(olderAgent.GetProperty("paused").GetBoolean() == false && olderAgent.GetProperty("durationSeconds").ValueKind == JsonValueKind.Null,
    "hub-status-defaults-when-agent-omits-fields");

response = await HubCall(HttpMethod.Post, "cast/control", new { action = "pause" }, token: controlToken);
var controlReply = await JsonOf(response);
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.Controls.Single() == ("pause", (int?)null)
    && controlReply.GetProperty("paused").GetBoolean() && controlReply.GetProperty("state").GetString() == "playing", "hub-control-pause");
await HubCall(HttpMethod.Post, "cast/control", new { action = "skip", seconds = -10 }, token: controlToken);
await HubCall(HttpMethod.Post, "cast/control", new { action = "skip", seconds = 30 }, token: controlToken);
await HubCall(HttpMethod.Post, "cast/control", new { action = "resume" }, token: controlToken);
Check(castAgent.Controls.SequenceEqual(new (string, int?)[] { ("pause", null), ("skip", -10), ("skip", 30), ("resume", null) }), "hub-control-skip-and-resume");
var controlsBefore = castAgent.Controls.Count;
var badControls = new object[] { new { action = "stop" }, new { action = "skip" }, new { action = "skip", seconds = 0 },
    new { action = "skip", seconds = 601 }, new { action = "skip", seconds = 1.5 }, new { action = "pause", seconds = 5 }, new { seconds = 5 } };
var badControlsRejected = true;
foreach (var bad in badControls)
{
    var reply = await HubCall(HttpMethod.Post, "cast/control", bad, token: controlToken);
    badControlsRejected &= reply.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(reply) == "Invalid hub request.";
}
Check(badControlsRejected && castAgent.Controls.Count == controlsBefore, "hub-control-rejects-bad-requests");
Check((await HubCall(HttpMethod.Post, "cast/control", new { action = "pause" })).StatusCode == HttpStatusCode.Unauthorized
    && castAgent.Controls.Count == controlsBefore, "hub-control-needs-token");
castAgent.ControlFailure = new CastControlRejectedException(409, "Nothing is playing.");
response = await HubCall(HttpMethod.Post, "cast/control", new { action = "pause" }, token: controlToken);
Check(response.StatusCode == HttpStatusCode.Conflict && await ErrorOf(response) == "Nothing is playing.", "hub-control-nothing-playing-409");
castAgent.ControlFailure = new CastControlRejectedException(400, "This TV can't do that.");
response = await HubCall(HttpMethod.Post, "cast/control", new { action = "skip", seconds = 30 }, token: controlToken);
Check(response.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(response) == "This TV can't do that.", "hub-control-unsupported-400");
castAgent.ControlFailure = new CastAgentUnavailableException("down");
response = await HubCall(HttpMethod.Post, "cast/control", new { action = "pause" }, token: controlToken);
Check(response.StatusCode == HttpStatusCode.BadGateway && await ErrorOf(response) == "The TV caster is not responding.", "hub-control-agent-down-502");
castAgent.ControlFailure = null;
castAgent.Status = new CastStatus(CastState.Idle, null, null, null);

// Client side: POST /v1/cast/control.
agentHandler.Delay = TimeSpan.Zero;
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(
    "{\"state\":\"playing\",\"title\":\"T\",\"positionSeconds\":51,\"paused\":true,\"durationSeconds\":1420,\"target\":\"" + kontorId + "\"}",
    Encoding.UTF8, "application/json") };
var controlled = await agentClient.ControlAsync("skip", -10, CancellationToken.None);
var controlCall = agentHandler.Calls.Last();
var controlJson = JsonDocument.Parse(controlCall.Body).RootElement;
Check(controlCall.Method == HttpMethod.Post && controlCall.Uri == "http://cast-agent.test:17300/v1/cast/control"
    && controlCall.Authorization == "Bearer " + agentSecret
    && controlJson.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "action", "seconds" })
    && controlJson.GetProperty("action").GetString() == "skip" && controlJson.GetProperty("seconds").GetInt32() == -10
    && controlled.Paused == true && controlled.DurationSeconds == 1420 && controlled.PositionSeconds == 51, "agent-client-control");
await agentClient.ControlAsync("pause", null, CancellationToken.None);
Check(JsonDocument.Parse(agentHandler.Calls.Last().Body).RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "action" }),
    "agent-client-control-without-seconds");
async Task<Exception?> ControlFailure(HttpStatusCode status, string body)
{
    agentHandler.Reply = _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    try { await agentClient.ControlAsync("pause", null, CancellationToken.None); return null; }
    catch (Exception error) { return error; }
}
var nothing = await ControlFailure(HttpStatusCode.Conflict, "{\"error\":\"Nothing is playing.\"}");
var cannot = await ControlFailure(HttpStatusCode.BadRequest, "{\"error\":\"This TV can't do that.\"}");
var invalid = await ControlFailure(HttpStatusCode.BadRequest, "{\"error\":\"Invalid control request.\"}");
var serverError = await ControlFailure(HttpStatusCode.InternalServerError, "{}");
Check(nothing is CastControlRejectedException { Status: 409, Message: "Nothing is playing." }
    && cannot is CastControlRejectedException { Status: 400, Message: "This TV can't do that." }
    && invalid is CastAgentUnavailableException && serverError is CastAgentUnavailableException, "agent-client-control-failures");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
    "{\"state\":\"playing\",\"title\":\"T\",\"positionSeconds\":3}", Encoding.UTF8, "application/json") };
var oldShape = await agentClient.GetStatusAsync(CancellationToken.None);
Check(oldShape.Paused is null && oldShape.DurationSeconds is null && oldShape.State == CastState.Playing, "agent-client-status-without-new-fields");
// ---- TVCAST-001 contract v2.7 (CR-16 stage 2, R46-R48): seek and the opening. Implementation agents must not edit this section. ----
castAgent.Failure = null; castAgent.ControlFailure = null; castAgent.Seeks.Clear(); castAgent.Controls.Clear();
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 61, null, kontorId, Paused: false, DurationSeconds: 1420,
    Opening: new CastOpening(144, 234));
var openingStatus = await JsonOf(await HubCall(HttpMethod.Get, "cast", token: controlToken));
Check(openingStatus.GetProperty("opening").GetProperty("startSeconds").GetDouble() == 144
    && openingStatus.GetProperty("opening").GetProperty("endSeconds").GetDouble() == 234, "hub-status-has-opening");
castAgent.Status = new CastStatus(CastState.Playing, "Show - 01.mkv", 61, null, kontorId, Paused: false, DurationSeconds: 1420);
Check((await JsonOf(await HubCall(HttpMethod.Get, "cast", token: controlToken))).GetProperty("opening").ValueKind == JsonValueKind.Null,
    "hub-status-opening-null");

response = await HubCall(HttpMethod.Post, "cast/control", new { action = "seek", positionSeconds = 734.5 }, token: controlToken);
Check(response.StatusCode == HttpStatusCode.Accepted && castAgent.Seeks.SequenceEqual(new[] { 734.5 }) && castAgent.Controls.Count == 0,
    "hub-control-seek");
await HubCall(HttpMethod.Post, "cast/control", new { action = "seek", positionSeconds = 0 }, token: controlToken);
Check(castAgent.Seeks.SequenceEqual(new[] { 734.5, 0.0 }), "hub-control-seek-to-start");
var seeksBefore = castAgent.Seeks.Count;
var badSeeks = new object[] { new { action = "seek" }, new { action = "seek", positionSeconds = -1 }, new { action = "seek", positionSeconds = "5" },
    new { action = "seek", positionSeconds = 5, seconds = 5 }, new { action = "seek", seconds = 5 } };
var badSeeksRejected = true;
foreach (var bad in badSeeks)
{
    var reply = await HubCall(HttpMethod.Post, "cast/control", bad, token: controlToken);
    badSeeksRejected &= reply.StatusCode == HttpStatusCode.BadRequest && await ErrorOf(reply) == "Invalid hub request.";
}
Check(badSeeksRejected && castAgent.Seeks.Count == seeksBefore, "hub-control-rejects-bad-seeks");
castAgent.ControlFailure = new CastControlRejectedException(409, "Nothing is playing.");
response = await HubCall(HttpMethod.Post, "cast/control", new { action = "seek", positionSeconds = 10 }, token: controlToken);
Check(response.StatusCode == HttpStatusCode.Conflict && await ErrorOf(response) == "Nothing is playing.", "hub-control-seek-nothing-playing");
castAgent.ControlFailure = null;
castAgent.Status = new CastStatus(CastState.Idle, null, null, null);

agentHandler.Delay = TimeSpan.Zero;
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(
    "{\"state\":\"playing\",\"title\":\"T\",\"positionSeconds\":734.5,\"paused\":false,\"durationSeconds\":1420,\"opening\":{\"startSeconds\":144,\"endSeconds\":234}}",
    Encoding.UTF8, "application/json") };
var sought = await agentClient.SeekAsync(734.5, CancellationToken.None);
var seekJson = JsonDocument.Parse(agentHandler.Calls.Last().Body).RootElement;
Check(agentHandler.Calls.Last().Uri == "http://cast-agent.test:17300/v1/cast/control"
    && seekJson.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "action", "positionSeconds" })
    && seekJson.GetProperty("action").GetString() == "seek" && seekJson.GetProperty("positionSeconds").GetDouble() == 734.5
    && sought.PositionSeconds == 734.5 && sought.Opening == new CastOpening(144, 234), "agent-client-seek-and-opening");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"Nothing is playing.\"}", Encoding.UTF8, "application/json") };
Exception? seekError = null;
try { await agentClient.SeekAsync(1, CancellationToken.None); } catch (Exception error) { seekError = error; }
Check(seekError is CastControlRejectedException { Status: 409 }, "agent-client-seek-rejection");
agentHandler.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
    "{\"state\":\"playing\",\"opening\":{\"startSeconds\":\"x\"}}", Encoding.UTF8, "application/json") };
var badOpening = await agentClient.GetStatusAsync(CancellationToken.None);
Check(badOpening.Opening is null && badOpening.State == CastState.Playing, "agent-client-ignores-bad-opening");
Console.WriteLine($"{passed} checks passed. ABI: {typeof(Shoko.Abstractions.Plugin.IPlugin).Assembly.GetName().Version}");

public class FakeClock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
public class FakeCastAgent : ICastAgent
{
    public readonly List<CastRequest> Started = new();
    public int StopCalls, StatusCalls;
    public Exception? Failure;
    public CastStatus Status = new(CastState.Idle, null, null, null);
    public IReadOnlyList<CastTarget> Targets = Array.Empty<CastTarget>();
    public readonly List<(string TargetId, Uri Url)> Pages = new(); // contract v2.3 (CR-12)
    public Exception? PageFailure;
    public readonly List<(string Action, int? Seconds)> Controls = new(); // contract v2.5 (CR-14)
    public Exception? ControlFailure;
    public readonly List<double> Seeks = new(); // contract v2.7 (CR-16)
    public Task<CastStatus> SeekAsync(double positionSeconds, CancellationToken cancellation)
    {
        if (ControlFailure is not null) throw ControlFailure;
        Seeks.Add(positionSeconds);
        return Task.FromResult(Status with { PositionSeconds = positionSeconds });
    }
    public Task<CastStatus> ControlAsync(string action, int? seconds, CancellationToken cancellation)
    {
        if (ControlFailure is not null) throw ControlFailure;
        Controls.Add((action, seconds));
        return Task.FromResult(Status with { Paused = action == "pause" ? true : action == "resume" ? false : Status.Paused });
    }
    public Task OpenPageAsync(string targetId, Uri url, CancellationToken cancellation)
    { if (PageFailure is not null) throw PageFailure; Pages.Add((targetId, url)); return Task.CompletedTask; }
    public Task<IReadOnlyList<CastTarget>> GetTargetsAsync(CancellationToken cancellation)
    { if (Failure is not null) throw Failure; return Task.FromResult(Targets); }
    public Task<CastStatus> StartAsync(CastRequest request, CancellationToken cancellation)
    { if (Failure is not null) throw Failure; Started.Add(request); return Task.FromResult(new CastStatus(CastState.Connecting, request.Title, null, null)); }
    public Task<CastStatus> GetStatusAsync(CancellationToken cancellation) { StatusCalls++; if (Failure is not null) throw Failure; return Task.FromResult(Status); }
    public Task StopAsync(CancellationToken cancellation) { if (Failure is not null) throw Failure; StopCalls++; return Task.CompletedTask; }
}
public class FakeCastSettings : ICastSettingsSource { public CastSettings? Value; public CastSettings? Read() => Value; }
public class FakeCastConfigurationStore : ICastConfigurationStore
{
    public Plugin.Configuration Value = new();
    public int Saves;
    public Plugin.Configuration Load() => new() { AgentUrl = Value.AgentUrl, AgentSecret = Value.AgentSecret, LanBaseUrl = Value.LanBaseUrl };
    public void Save(Plugin.Configuration configuration)
    { Saves++; Value = new() { AgentUrl = configuration.AgentUrl, AgentSecret = configuration.AgentSecret, LanBaseUrl = configuration.LanBaseUrl }; }
}
public class CapturedLogs : ILoggerProvider
{
    private readonly List<(string Category, string Text)> lines = new();
    public ILogger CreateLogger(string category) => new Sink(this, category);
    public string TextFor(string categoryPrefix) { lock (lines) return string.Join("\n", lines.Where(l => l.Category.StartsWith(categoryPrefix)).Select(l => l.Text)); }
    public void Dispose() { }
    private sealed class Sink(CapturedLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        { lock (owner.lines) owner.lines.Add((category, format(state, error) + " " + error)); }
    }
}
public class RecordingHandler : HttpMessageHandler
{
    public sealed record Call(HttpMethod Method, string Uri, string? Authorization, string Body);
    public readonly List<Call> Calls = new();
    public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new HttpResponseMessage(HttpStatusCode.OK);
    public TimeSpan Delay = TimeSpan.Zero;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellation);
        Calls.Add(new(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellation);
        return Reply(request);
    }
}
public class Stub : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Callback = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Callback(method!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> callback) where T : class
    { var stub = Create<T, Stub>(); ((Stub)(object)stub).Callback = callback; return stub; }
}
public class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers["apikey"] == "test"
        ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "test") }, "test")), "test"))
        : AuthenticateResult.NoResult());
}
