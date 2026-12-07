using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Scout.Core;
using Scout.Core.Subtitles;

static partial class OpenSubtitlesTests
{
    const string TraceId = "68a33bb23794a128-IAD";
    const string RequestId = "bcda1401-75d8-4d4a-8c37-221048dac916";
    const string HiddenPath = "private-opaque-path";
    const string HiddenToken = "private-query-value";

    static HttpResponseMessage Error(HttpStatusCode status, int? retrySeconds = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("raw-service-marker") };
        if (retrySeconds is {} seconds) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    static long FileId(HttpRequestMessage request) =>
        JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!["file_id"]!.GetValue<long>();

    static SubtitleReferenceSet Fetch(Fixture fixture, List<TimeSpan> waits, Episode[]? guide = null, SeriesIdentity? series = null) =>
        fixture.Source((delay, token) => { token.ThrowIfCancellationRequested(); waits.Add(delay); return Task.CompletedTask; })
               .LoadAsync(series ?? Series, guide ?? Guide, fixture.Logs, default).GetAwaiter().GetResult();

    static void Redacted(string text)
    {
        foreach (string forbidden in new[]{"fake-open-key", "fake-user", "fake-password", HiddenPath, HiddenToken,
                                          "raw-service-marker", "cookies-are-private", "parent_tmdb_id=", "https://dl."})
            Check(!text.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "Diagnostics exposed a private value");
    }

    static void DownloadFailureTests(Action<string,Action> test, string temp)
    {
        test("OpenSubtitles identifies login, search, ticket, and caption GET errors without exposing sensitive request material", () =>
        {
            var operations = new[]
            {
                (OpenSubtitlesOperation.Login, "login (POST)", "api.opensubtitles.com"),
                (OpenSubtitlesOperation.Search, "search (GET)", "vip-api.opensubtitles.com"),
                (OpenSubtitlesOperation.RequestDownloadLink, "request download link (POST)", "vip-api.opensubtitles.com"),
                (OpenSubtitlesOperation.FetchCaptionFile, "fetch caption file (GET)", "dl.opensubtitles.com")
            };
            foreach (var (expected, label, host) in operations)
            {
                var credentials = new OpenSubtitlesCredentials("fake-open-key", "fake-user", "fake-password");
                using var api = new OpenSubtitlesApi(credentials, new Handler((request, _) =>
                {
                    string path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/login") && expected != OpenSubtitlesOperation.Login)
                        return Task.FromResult(Json(new(){["token"]="fake-user-token",["base_url"]="vip-api.opensubtitles.com"}));
                    if (path.EndsWith("/download") && expected == OpenSubtitlesOperation.FetchCaptionFile)
                        return Task.FromResult(Json(new(){["link"]=$"https://dl.opensubtitles.com/{HiddenPath}?sig={HiddenToken}"}));
                    var failure = Error(HttpStatusCode.ServiceUnavailable, 120);
                    failure.Headers.TryAddWithoutValidation("CF-Ray", TraceId);
                    failure.Headers.TryAddWithoutValidation("X-Request-ID", RequestId);
                    failure.Headers.TryAddWithoutValidation("Set-Cookie", "cookies-are-private");
                    return Task.FromResult(failure);
                }));
                try
                {
                    if (expected == OpenSubtitlesOperation.Search) api.Search("parent_tmdb_id","123",2,1,default).GetAwaiter().GetResult();
                    else api.Download(1001,default).GetAwaiter().GetResult();
                    throw new Exception("Expected operation-specific failure.");
                }
                catch (OpenSubtitlesAccessException ex)
                {
                    Check(ex.Operation == expected && ex.Status == HttpStatusCode.ServiceUnavailable && ex.RetryAfter > DateTimeOffset.UtcNow.AddMinutes(1));
                    Check(ex.Message.Contains(label, StringComparison.OrdinalIgnoreCase) && ex.Message.Contains(host) && ex.Message.Contains("503"));
                    Check(Regex.IsMatch(ex.Message, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC") &&
                          ex.Message.Contains("Retry-After",StringComparison.OrdinalIgnoreCase));
                    Check(ex.Message.Contains(TraceId) && ex.Message.Contains(RequestId));
                    Redacted(ex.ToString());
                }
            }
        });
        test("OpenSubtitles omits malformed, multi-valued, and secret-looking response IDs", () =>
        {
            string[] unsafeIds = ["fake-open-key", "fake-user-token", "fake-password", HiddenPath, HiddenToken, "bad/path?sig=avoid", new string('x',100)];
            foreach (string unsafeId in unsafeIds)
            {
                using var api = new OpenSubtitlesApi(new("fake-open-key","fake-user","fake-password"), new Handler((r,_) =>
                {
                    var path = r.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/login")) return Task.FromResult(Json(new(){["base_url"]="api.opensubtitles.com",["token"]="fake-user-token"}));
                    if (path.EndsWith("/download")) return Task.FromResult(Json(new(){["link"]=$"https://dl.opensubtitles.com/{HiddenPath}?sig={HiddenToken}"}));
                    var failure = Error(HttpStatusCode.Forbidden);
                    failure.Headers.TryAddWithoutValidation("X-Request-ID",unsafeId);
                    failure.Headers.TryAddWithoutValidation("CF-Ray",new[]{TraceId, "1f0ace1234567890-SFO"});
                    return Task.FromResult(failure);
                }));
                try { api.Download(1,default).GetAwaiter().GetResult(); throw new Exception("Expected rejected request."); }
                catch (OpenSubtitlesAccessException ex)
                {
                    Redacted(ex.Message);
                    Check(!ex.Message.Contains(unsafeId) && !ex.Message.Contains(TraceId) && !ex.Message.Contains("1f0ace1234567890-SFO"));
                }
            }
        });
        test("A failed ticket can yield to another file and later recover from a cached search without repeating successful tickets", () =>
        {
            string root = Path.Combine(temp,"open-isolated-ticket");
            var f = new Fixture(root) { Search = _ => Page(Entry(),Entry(),Entry(1002,102,"Golden River")) };
            var tickets = new List<long>(); var waits = new List<TimeSpan>(); bool failed = false;
            f.Override = r =>
            {
                if (!r.RequestUri!.AbsolutePath.EndsWith("/download")) return null!;
                var id = FileId(r); tickets.Add(id);
                if (id != 1001 || failed) return null!;
                failed = true; var error = Error(HttpStatusCode.ServiceUnavailable,4);
                error.Headers.TryAddWithoutValidation("X-Request-ID",RequestId);
                return error;
            };
            var first = Fetch(f,waits);
            Check(tickets.SequenceEqual([1001L,1002]) && first.References.Count == 1 &&
                  first.References.Single().Url.EndsWith("/1002") && waits.Count == 1 && waits[0].TotalSeconds is >3 and <=4);
            var manifests = Directory.EnumerateFiles(root,"manifest.json",SearchOption.AllDirectories).ToArray();
            Check(manifests.Length == 1 && !Data.Read(manifests[0]).Bool("complete"));
            string log = string.Join("\n",f.Logs.Lines);
            foreach (string clue in new[]{"season 02","1001","request download link (POST)","503",RequestId})
                Check(log.Contains(clue,StringComparison.OrdinalIgnoreCase) && first.Note.Contains(clue,StringComparison.OrdinalIgnoreCase), "Missing failed operation detail: "+clue);
            Redacted(log+" "+first.Note+" "+File.ReadAllText(manifests[0]));
            int before = f.Requests.Count;
            var recovered = Fetch(f,waits);
            Check(recovered.References.Count == 2 && tickets.SequenceEqual([1001L,1002,1001]) && waits.Count == 1);
            Check(!f.Requests.Skip(before).Any(r=>r.Uri.AbsolutePath.EndsWith("/subtitles")));
        });
        test("Three distinct transient download failures stop a scan across pages and seasons without losing a successful reference", () =>
        {
            var f = new Fixture(Path.Combine(temp,"open-failure-cap"));
            f.Search = r =>
            {
                if (!r.RequestUri!.Query.Contains("season_number=1")) return Page(Entry(1003,102,"Golden River"),Entry(1004,102,"Golden River"));
                bool second = r.RequestUri.Query.Contains("page=2");
                var page = second ? Page(Entry(1001,102,"Golden River"),Entry(1002,102,"Golden River")) : Page(Entry(1001,102,"Golden River"),Entry(2001));
                page["page"] = second ? 2 : 1; page["total_pages"] = 2; return page;
            };
            var tickets = new List<long>(); var waits = new List<TimeSpan>();
            f.Override = r =>
            {
                if (!r.RequestUri!.AbsolutePath.EndsWith("/download")) return null!;
                var id = FileId(r); tickets.Add(id);
                return id == 2001 ? null! : Error(HttpStatusCode.ServiceUnavailable);
            };
            var result = Fetch(f,waits,[new(103,1,1,"Earlier"),..Guide]);
            Check(result.References.Single().Url.EndsWith("/2001") && tickets.SequenceEqual([1001L,2001,1002,1003]));
            Check(waits.SequenceEqual([TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2)]));
        });
        test("OpenSubtitles pauses immediately on caption permission, API download limits, and long server Retry-After across Scouts", () =>
        {
            foreach (var status in new[]{HttpStatusCode.Unauthorized,HttpStatusCode.Forbidden,HttpStatusCode.NotAcceptable,HttpStatusCode.TooManyRequests,HttpStatusCode.ServiceUnavailable})
            {
                var f = new Fixture(Path.Combine(temp,"open-ticket-stop-"+status)){Search=_=>Page(Entry(),Entry(1002,102,"Golden River"))};
                bool captionFailure = status == HttpStatusCode.Forbidden;
                f.Override = r => (captionFailure ? r.RequestUri!.Host == "dl.opensubtitles.com" : r.RequestUri!.AbsolutePath.EndsWith("/download"))
                    ? Error(status,status==HttpStatusCode.ServiceUnavailable?120:null) : null!;
                var waits = new List<TimeSpan>(); var result = Fetch(f,waits);
                Check(result.References.Count == 0 && waits.Count == 0 && f.Requests.Count(r=>r.Uri.AbsolutePath.EndsWith("/download"))==1);
                Check(result.Note.Contains(((int)status).ToString()) && result.Note.Contains(captionFailure?"fetch caption file (GET)":"request download link (POST)",StringComparison.OrdinalIgnoreCase));
                int before = f.Requests.Count;
                Check(Fetch(f,waits,series:Series with {Id="777"}).References.Count == 0 && f.Requests.Count == before);
                Redacted(result.Note);
            }
        });
        test("OpenSubtitles retries the signed caption GET without issuing a second ticket and enforces a consumed final allowance", () =>
        {
            foreach (bool fileRecovers in new[]{true,false})
            {
                var f = new Fixture(Path.Combine(temp,"open-caption-retry-"+fileRecovers))
                    { Remaining=0, Search=_=>Page(Entry(),Entry(1002,102,"Golden River")) };
                int fileGets = 0;
                f.Override = r => r.RequestUri!.Host == "dl.opensubtitles.com" && (++fileGets<3 || !fileRecovers)
                    ? Error(HttpStatusCode.ServiceUnavailable) : null!;
                var waits = new List<TimeSpan>(); var result = Fetch(f,waits);
                Check(fileGets == 3 && f.Requests.Count(r=>r.Uri.AbsolutePath.EndsWith("/download"))==1 &&
                      result.References.Count == (fileRecovers?1:0) && result.Note.Contains("quota", StringComparison.OrdinalIgnoreCase));
                Check(waits.SequenceEqual([TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2)]));
                int before = f.Requests.Count;
                Fetch(f,waits,series:Series with {Id="888"});
                Check(f.Requests.Count == before);
            }
        });
    }
}
