using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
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
        private readonly HttpClient _http;
        public YouTubeMusicProvider(HttpClient http) { _http = http; }
        public async Task<SearchPage> Search(string query, string continuation, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(query)) return new SearchPage();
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
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync();
            token.ThrowIfCancellationRequested();
            if (text.Length > 8 * 1024 * 1024) throw new System.IO.InvalidDataException("Search response too large.");
            return Parse(JObject.Parse(text));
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

            return videoId != null && Regex.IsMatch(videoId, "^[A-Za-z0-9_-]{11}$");
        }

        private async Task<SearchPage> LookupVideo(string id, CancellationToken token)
        {
            var watch = Uri.EscapeDataString("https://www.youtube.com/watch?v=" + id);
            using var response = await _http.GetAsync("https://www.youtube.com/oembed?format=json&url=" + watch, token);
            response.EnsureSuccessStatusCode();
            var info = JObject.Parse(await response.Content.ReadAsStringAsync());
            token.ThrowIfCancellationRequested();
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

        public static SearchPage Parse(JObject response)
        {
            var page = new SearchPage();
            var root = response["continuationContents"]?["musicShelfContinuation"] ?? response["contents"];
            if (root == null) return page;
            var seen = new HashSet<string>();
            foreach (var property in ((JContainer)root).DescendantsAndSelf().OfType<JProperty>().Where(p => p.Name == "musicResponsiveListItemRenderer"))
            {
                var row = property.Value;
                var id = (string)row["playlistItemData"]?["videoId"] ?? (string)row["navigationEndpoint"]?["watchEndpoint"]?["videoId"];
                if (id == null)
                    id = row.SelectTokens("$..watchEndpoint.videoId").Select(t => (string)t).FirstOrDefault();
                if (id == null || !Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$") || !seen.Add(id)) continue;
                var columns = row["flexColumns"] as JArray;
                var title = Text(columns?.First?["musicResponsiveListItemFlexColumnRenderer"]?["text"]);
                if (string.IsNullOrWhiteSpace(title)) continue;
                var metadata = columns?.Skip(1).SelectMany(c => c.SelectTokens("$..runs[*]")).ToArray() ?? Array.Empty<JToken>();
                var artistRuns = metadata.Where(t => ((string)t["navigationEndpoint"]?["browseEndpoint"]?["browseId"] ?? "").StartsWith("UC", StringComparison.Ordinal));
                var album = metadata.FirstOrDefault(t => ((string)t["navigationEndpoint"]?["browseEndpoint"]?["browseId"] ?? "").StartsWith("MPRE", StringComparison.Ordinal));
                var artist = string.Join(", ", artistRuns.Select(t => (string)t["text"]).Distinct());
                var duration = metadata.Concat(row.SelectTokens("$..fixedColumns..runs[*]")).Select(t => (string)t["text"])
                    .Where(t => t != null && Regex.IsMatch(t, "^\\d{1,3}:\\d{2}(:\\d{2})?$"))
                    .Select(ParseDuration).FirstOrDefault();
                var thumbnails = row.SelectTokens("$..thumbnails[*]").OrderByDescending(t => (int?)t["width"] ?? 0);
                page.Tracks.Add(new RemoteTrack
                {
                    VideoId = id, Title = title, Artist = artist, Album = (string)album?["text"] ?? "",
                    DurationSeconds = duration, ArtworkUrl = (string)thumbnails.FirstOrDefault()?["url"] ?? ""
                });
            }
            page.Continuation = root.SelectTokens("$..nextContinuationData.continuation").Select(t => (string)t).FirstOrDefault()
                ?? root.SelectTokens("$..continuationCommand.token").Select(t => (string)t).FirstOrDefault();
            if (page.Tracks.Count == 0) page.Continuation = null;
            return page;
        }
        private static string Text(JToken text) => text?["runs"] is JArray runs
            ? string.Concat(runs.Select(r => (string)r["text"])) : (string)text?["simpleText"] ?? "";
        private static int ParseDuration(string text)
        {
            var total = 0;
            foreach (var part in text.Split(':')) total = checked(total * 60 + int.Parse(part));
            return total;
        }
    }
}
