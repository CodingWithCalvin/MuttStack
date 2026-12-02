using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using Scout.Core;
using Scout.Core.Subtitles;

static class SubSourceTests {
    private const string Key = "isolated-subsource-key";
    private static readonly SeriesIdentity Series = new("tmdb", "321", "Sample Series");
    private static readonly Episode[] Guide = [new(23, 6, 1, "The Wrong Mountain")];
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(respond(r));
    }
    private sealed class Progress : IProgress<string> {
        public void Report(string value) => Check(!value.Contains(Key), "Credential leaked to progress");
    }
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private static HttpResponseMessage Archive() {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true)) {
            using var stream = new StreamWriter(archive.CreateEntry("Show.S06E01.The.Wrong.Mountain.srt").Open());
            for (int i = 0; i < 150; i++)
                stream.WriteLine($"{i + 1}\n{TimeSpan.FromSeconds(3*i):hh\\:mm\\:ss},000 --> {TimeSpan.FromSeconds(3*i+2):hh\\:mm\\:ss},000\nThe zebra{i} follows its friend past the floating crystal{i}.\n");
        }
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) };
    }
    private static SubSourceReferences Provider(string root, string? key, Func<Uri, HttpResponseMessage> respond) =>
        new(root, key, "isolated-metadata-key", () => new Handler(request => {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Authority) == "https://api.subsource.net" &&
                !uri.Query.Contains(Key) && request.Headers.GetValues("X-API-Key").Single() == key &&
                request.Headers.Authorization == null, "Wrong credential scope");
            return respond(uri);
        }), () => new Handler(request => {
            Check(request.RequestUri!.Host == "api.themoviedb.org" && !request.Headers.Contains("X-API-Key"), "SubSource credential sent to metadata provider");
            return Json("""{"id":321,"imdb_id":"tt123"}""");
        }));
    private const string Titles = """{"success":true,"data":[{"movieId":41,"imdbId":"tt123","tmdbId":321,"type":"series","season":6},{"movieId":50,"imdbId":"tt999","type":"series","season":6},{"movieId":51,"imdbId":"tt123","tmdbId":999,"type":"series","season":6},{"movieId":52,"imdbId":"tt123","type":"series","season":4}]}""";
    private const string Releases = """{"data":[{"subtitleId":10,"movieId":41,"language":"English","foreignParts":false},{"subtitleId":11,"movieId":50,"language":"English"},{"subtitleId":12,"movieId":41,"language":"Spanish"},{"subtitleId":13,"movieId":41,"language":"English","foreignParts":true}],"pagination":{"page":1,"pages":2}}""";
    private static SubtitleReferenceSet Load(ISubtitleReferenceSource source) => source.LoadAsync(Series, Guide, new Progress(), default).GetAwaiter().GetResult();

    public static void Run(Action<string, Action> test, string temp) {
        test("SubSource validates series and language, pages English releases, and keeps mislabeled upload titles out of automatic assignments", () => {
            string root = Path.Combine(temp, "subsource-references"); int requests = 0;
            var provider = Provider(root, Key, uri => {
                requests++;
                if (uri.AbsolutePath.EndsWith("movies/search")) {
                    Check(uri.Query.Contains("imdb=tt123") && uri.Query.Contains("season=6"), "Wrong season lookup");
                    return Json(Titles);
                }
                if (uri.AbsolutePath.EndsWith("/subtitles")) {
                    Check(uri.Query.Contains("movieId=41") && uri.Query.Contains("language=english"), "Unverified series selected");
                    return Json(uri.Query.Contains("page=2") ? """{"data":[],"pagination":{"page":2,"pages":2}}""" : Releases);
                }
                Check(uri.AbsolutePath == "/api/v1/subtitles/10/download", "Invalid release fetched");
                return Archive();
            });
            var set = Load(provider);
            var item = set.References.Single();
            Check(item.Name.Contains("Wrong.Mountain") && ReferenceTitles.Find(item, Guide, out _) == null, "Upload title supplied a catalog identity");
            var match = new SubtitleMatcher(provider, root).IdentifyAsync(item.Cues, Guide, Series, new Progress(), default).GetAwaiter().GetResult();
            Check(match.Result == null && match.Details.Bool("text_supported"), "Exact dialogue and a misleading release name must remain unassigned");
            Check(requests == 4 && Load(Provider(root, null, _ => throw new Exception("Offline cache opened network"))).References.Count == 1, "Saved downloads or cached searches weren't reused");
            Check(!Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Any(p => File.ReadAllText(p).Contains(Key)), "Credential leaked to cache");
        });
        test("SubSource rate limit survives subsequent runs without discarding references from other providers", () => {
            string root = Path.Combine(temp, "subsource-limit"); int calls = 0;
            var provider = Provider(root, Key, _ => {
                calls++;
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
                return response;
            });
            var source = new CombinedSubtitleReferences(("Existing", new ExistingSource()), ("SubSource", provider));
            var first = Load(source); var second = Load(source);
            Check(first.References.Count == 1 && second.References.Count == 1 && calls == 1 && second.Note.Contains("rate limit"), "Provider rejected cached references or retried during cooldown");
        });
        test("SubSource unavailable searches and redirects cannot become cached empty results", () => {
            string root = Path.Combine(temp, "subsource-unavailable"); int calls = 0;
            var provider = Provider(root, Key, _ => {
                calls++;
                if (calls == 1) return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.invalid/download") } };
                return Json("""{"success":true,"data":[]}""");
            });
            Check(Load(provider).Note.Contains("unavailable"), "Redirect should be a failed request");
            Check(Load(provider).Note.Contains("No verified SubSource listing") && calls == 2, "Failed response was cached as an empty result");
            Check(Load(provider).References.Count == 0 && calls == 2, "Successful empty query was retried");
        });
    }

    private sealed class ExistingSource : ISubtitleReferenceSource {
        public Task<SubtitleReferenceSet> LoadAsync(SeriesIdentity series, IReadOnlyList<Episode> catalog, IProgress<string> progress, CancellationToken ct) =>
            Task.FromResult(new SubtitleReferenceSet(series, [new("peer", "example.srt", "", "", 6, [new(1, "Original recording dialogue")])]));
    }
}
