using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public interface IRemoteSearchProvider
    {
        Task<SearchPage> Search(string query, string continuation, CancellationToken token);
    }

    /// <summary>Original wire-format implementation, informed by ArchiveTune core's search/parser.
    /// Private WEB_REMIX endpoint may change; no account cookies or playback tokens are collected.</summary>
    public sealed class YouTubeMusicProvider : IRemoteSearchProvider
    {
        private const int MaxSearchResponseBytes = 8 * 1024 * 1024;
        private readonly HttpClient _http;
        // Returning to a recent search should not require another round trip. Only
        // keep small, successful pages in memory, scoped to this provider instance.
        private readonly Dictionary<(string Query, string Cursor), (long Created, SearchPage Page)> _recent = new();
        private readonly Func<long> _milliseconds;
        private const long Lifetime = 60_000;
        private const int Capacity = 12;

        public YouTubeMusicProvider(HttpClient http) : this(http, ElapsedTime()) { }

        private static Func<long> ElapsedTime()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            return () => clock.ElapsedMilliseconds;
        }

        internal YouTubeMusicProvider(HttpClient http, Func<long> milliseconds)
        {
            _http = http;
            _milliseconds = milliseconds;
        }

        private static SearchPage Snapshot(SearchPage page) => new()
        {
            Tracks = page.Tracks.Select(track => track.Copy()).ToList(),
            Continuation = page.Continuation
        };

        internal bool TryGetRecent(string query, string continuation, out SearchPage page)
        {
            lock (_recent)
            {
                if (_recent.TryGetValue((query, continuation ?? ""), out var hit) && _milliseconds() - hit.Created < Lifetime)
                {
                    page = Snapshot(hit.Page);
                    return true;
                }
            }
            page = null;
            return false;
        }

        public async Task<SearchPage> Search(string query, string continuation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(query)) return new SearchPage();
            if (TryGetRecent(query, continuation, out var recent)) return recent;
            var key = (Query: query, Cursor: continuation ?? "");
            var page = await Fetch(query, continuation, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (page.Tracks.Count is > 0 and <= 100 && query.Length <= 512 && key.Cursor.Length <= 4096 &&
                (page.Continuation?.Length ?? 0) <= 4096 && page.Tracks.All(t =>
                    (t.Title?.Length ?? 0) + (t.Artist?.Length ?? 0) + (t.Album?.Length ?? 0) + (t.ArtworkUrl?.Length ?? 0) <= 8192))
            {
                lock (_recent)
                {
                    if (_recent.Count >= Capacity && !_recent.ContainsKey(key))
                        _recent.Remove(_recent.OrderBy(entry => entry.Value.Created).First().Key);
                    _recent[key] = (_milliseconds(), Snapshot(page));
                }
            }
            return page;
        }

        private async Task<SearchPage> Fetch(string query, string continuation, CancellationToken token)
        {
            if (TryGetVideoId(query, out var videoId))
                return string.IsNullOrEmpty(continuation) ? await LookupVideo(videoId, token) : new SearchPage();
            var body = new JObject
            {
                ["context"] = new JObject { ["client"] = new JObject
                {
                    ["clientName"] = "WEB_REMIX", ["clientVersion"] = "1.20261125.01.00", ["hl"] = "en", ["gl"] = "US"
                }}
            };
            if (string.IsNullOrEmpty(continuation))
            {
                body["query"] = query;
                body["params"] = "EgWKAQIQAWoKEAkQChAFEAMQBA%3D%3D"; // Video filter, not song-to-video substitution.
            }
            else body["continuation"] = continuation;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://music.youtube.com/youtubei/v1/search?prettyPrint=false");
            request.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 YARG-RemoteLibrary/0.1");
            request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_http.Timeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            return Parse(await ReadResponse(response, deadline.Token).ConfigureAwait(false));
        }

        internal static bool TryGetVideoId(string query, out string videoId)
        {
            videoId = null;
            if (!Uri.TryCreate(query?.Trim(), UriKind.Absolute, out var url) ||
                (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
                !url.IsDefaultPort || !string.IsNullOrEmpty(url.UserInfo))
                return false;

            if (url.Host == "youtu.be")
                videoId = url.AbsolutePath.Trim('/');
            else if (url.Host is "youtube.com" or "www.youtube.com" or "music.youtube.com" or "m.youtube.com")
            {
                var path = url.AbsolutePath.TrimEnd('/');
                if (path == "/watch")
                    videoId = url.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("v=", StringComparison.Ordinal))?.Substring(2);
                else
                {
                    int separator = path.LastIndexOf('/');
                    if (separator > 0 && path.Substring(0, separator) is "/shorts" or "/live" or "/embed")
                        videoId = path.Substring(separator + 1);
                }
            }

            return RemoteTrack.IsVideoId(videoId);
        }

        private async Task<SearchPage> LookupVideo(string id, CancellationToken token)
        {
            var watch = Uri.EscapeDataString("https://www.youtube.com/watch?v=" + id);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_http.Timeout);
            using var response = await _http.GetAsync("https://www.youtube.com/oembed?format=json&url=" + watch,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var info = await ReadResponse(response, deadline.Token).ConfigureAwait(false);
            var track = new RemoteTrack
            {
                VideoId = id,
                Title = (string)info["title"] ?? "",
                Artist = (string)info["author_name"] ?? "",
                ArtworkUrl = (string)info["thumbnail_url"] ?? ""
            };
            track.Validate();
            return new SearchPage { Tracks = { track } };
        }

        private static async Task<JObject> ReadResponse(HttpResponseMessage response, CancellationToken token)
        {
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length > MaxSearchResponseBytes) throw new InvalidDataException("Search response too large.");
            using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream((int)(length ?? 0));
            var chunk = new byte[8192];
            int read;
            while ((read = await source.ReadAsync(chunk, 0, chunk.Length, token).ConfigureAwait(false)) != 0)
            {
                if (buffer.Length + read > MaxSearchResponseBytes)
                    throw new InvalidDataException("Search response too large.");
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var text = new StreamReader(buffer);
            using var json = new JsonTextReader(text);
            var result = await JObject.LoadAsync(json, token).ConfigureAwait(false);
            // Match JObject.Parse's rejection of additional JSON content.
            while (await json.ReadAsync(token).ConfigureAwait(false))
            {
            }
            return result;
        }

        public static SearchPage Parse(JObject response)
        {
            var page = new SearchPage();
            var root = response["continuationContents"]?["musicShelfContinuation"] ?? response["contents"];
            if (root is not JContainer container) return page;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string next = null, command = null;
            foreach (var property in Properties(container, "musicResponsiveListItemRenderer", includeCursors: true))
            {
                // Both continuation formats can appear. Prefer the shelf cursor
                // regardless of document order, without rescanning the whole page.
                if (property.Name == "nextContinuationData")
                    next ??= (string)(property.Value as JObject)?["continuation"];
                else if (property.Name == "continuationCommand")
                    command ??= (string)(property.Value as JObject)?["token"];
                if (property.Name != "musicResponsiveListItemRenderer" || property.Value is not JObject row) continue;
                var id = (string)row["playlistItemData"]?["videoId"] ?? (string)row["navigationEndpoint"]?["watchEndpoint"]?["videoId"];
                id ??= Properties(row, "watchEndpoint").Select(endpoint => (string)endpoint.Value["videoId"]).FirstOrDefault(value => value != null);
                if (!RemoteTrack.IsVideoId(id) || seen.Contains(id)) continue;
                var columns = row["flexColumns"] as JArray;
                var title = Text(columns?.First?["musicResponsiveListItemFlexColumnRenderer"]?["text"]);
                if (string.IsNullOrWhiteSpace(title)) continue;
                seen.Add(id);

                var artists = new List<string>();
                string album = null;
                int duration = 0;
                bool hasDuration = false;
                if (columns != null)
                {
                    for (int i = 1; i < columns.Count; i++)
                    {
                        foreach (var run in FindArrayItems(columns[i], "runs"))
                        {
                            var text = (string)run["text"];
                            var browseId = (string)run["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
                            if (browseId != null && browseId.StartsWith("UC", StringComparison.Ordinal) && !artists.Contains(text))
                                artists.Add(text);
                            if (album == null && browseId != null && browseId.StartsWith("MPRE", StringComparison.Ordinal))
                                album = text ?? "";
                            if (!hasDuration) hasDuration = TryParseDuration(text, out duration);
                        }
                    }
                }
                if (!hasDuration)
                {
                    foreach (var fixedColumns in Properties(row, "fixedColumns"))
                    {
                        foreach (var run in FindArrayItems(fixedColumns.Value, "runs"))
                        {
                            if (TryParseDuration((string)run["text"], out duration))
                            {
                                hasDuration = true;
                                break;
                            }
                        }
                        if (hasDuration) break;
                    }
                }

                JToken widest = null;
                int maxWidth = 0;
                foreach (var thumbnail in FindArrayItems(row, "thumbnails"))
                {
                    int width = (int?)thumbnail["width"] ?? 0;
                    if (widest != null && width <= maxWidth) continue;
                    widest = thumbnail;
                    maxWidth = width;
                }
                page.Tracks.Add(new RemoteTrack
                {
                    VideoId = id, Title = title, Artist = string.Join(", ", artists), Album = album ?? "",
                    DurationSeconds = duration, ArtworkUrl = (string)widest?["url"] ?? ""
                });
            }
            if (page.Tracks.Count > 0) page.Continuation = next ?? command;
            return page;
        }

        private static IEnumerable<JProperty> Properties(JToken node, string name, bool includeCursors = false)
        {
            if (node is not JContainer container) yield break;
            // Walk the linked tokens directly so nested objects do not allocate enumerators.
            var current = container.First;
            while (current != null)
            {
                if (current is JProperty property && (property.Name == name ||
                    includeCursors && property.Name is "nextContinuationData" or "continuationCommand"))
                    yield return property;
                if (current is JContainer child && child.First != null)
                {
                    current = child.First;
                    continue;
                }
                while (current != container && current.Next == null)
                    current = current.Parent;
                if (current == container) yield break;
                current = current.Next;
            }
        }

        private static IEnumerable<JToken> FindArrayItems(JToken node, string name)
        {
            foreach (var property in Properties(node, name))
            {
                if (property.Value is not JArray array) continue;
                foreach (var item in array)
                    yield return item;
            }
        }

        private static string Text(JToken text)
        {
            if (text?["runs"] is not JArray runs) return (string)text?["simpleText"] ?? "";
            if (runs.Count == 1) return (string)runs[0]["text"];
            return string.Concat(runs.Select(run => (string)run["text"]));
        }

        private static bool TryParseDuration(string text, out int seconds)
        {
            seconds = 0;
            if (text == null) return false;

            int firstSeparator = text.IndexOf(':');
            if (firstSeparator < 1 || firstSeparator > 3) return false;
            int rest = text.Length - firstSeparator - 1;
            if (rest != 2 && (rest != 5 || text[firstSeparator + 3] != ':')) return false;

            int total = 0;
            int part = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (i == firstSeparator || (rest == 5 && i == firstSeparator + 3))
                {
                    if (i != firstSeparator && part >= 60) return false;
                    total = total * 60 + part;
                    part = 0;
                }
                else
                {
                    int digit = text[i] - '0';
                    if ((uint)digit > 9) return false;
                    part = part * 10 + digit;
                }
            }
            if (part >= 60) return false;
            seconds = total * 60 + part;
            return true;
        }
    }
}
