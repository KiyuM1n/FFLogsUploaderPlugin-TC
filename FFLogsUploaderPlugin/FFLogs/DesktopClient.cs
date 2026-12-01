using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace FFLogsUploaderPlugin.FFLogs;

public class DesktopClient : IDisposable
{
    private const string BaseUrl = "https://cn.fflogs.com";
    private const string GameVersionId = "ff-live-cn";

    private volatile string archonAppLiteVersion = ArchonVersion.Default;

    /// <summary>The Archon App version currently sent in the User-Agent and in API requests.</summary>
    public string ArchonAppLiteVersion => archonAppLiteVersion;

    /// <summary>Where <see cref="ArchonAppLiteVersion"/> came from.</summary>
    internal ArchonVersion.Source ArchonVersionSource { get; private set; } = ArchonVersion.Source.Default;

    private static string BuildUserAgent(string archonVersion) =>
        $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) ArchonAppLite/{archonVersion} Chrome/142.0.7444.265 Electron/39.8.10 Safari/537.36";
    
    private readonly JsonSerializerSettings jsonSerializerSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver()
    };
    private readonly CookieContainer cookies = new();
    private readonly HttpClient httpClient;

    public DesktopClient()
    {
        // The User-Agent is added per request (see UserAgentHandler) so the Archon version can change at runtime
        // without mutating DefaultRequestHeaders while other requests are in flight.
        httpClient = new HttpClient(new UserAgentHandler(
                                        () => BuildUserAgent(archonAppLiteVersion),
                                        new RetryHandler(new HttpClientHandler
                                        {
                                            CookieContainer = cookies,
                                            UseCookies = true,
                                            AutomaticDecompression = DecompressionMethods.All
                                        })))
        {
            BaseAddress = new Uri(BaseUrl),
            DefaultRequestHeaders =
            {
                { "accept", "*/*" },
                { "accept-language", "en-US" },
                { "sec-ch-ua", "\"Not)A;Brand\";v=\"8\", \"Chromium\";v=\"142\"" },
                { "sec-ch-ua-mobile", "?0" },
                { "sec-ch-ua-platform", "\"Windows\"" },
                { "sec-fetch-site", "cross-site" },
                { "sec-fetch-mode", "cors" },
                { "sec-fetch-dest", "empty" },
                { "sec-fetch-storage-access", "active" }
            },
        };
    }

    /// <summary>Changes the Archon version used from the next request on.</summary>
    internal void SetArchonVersion(string version, ArchonVersion.Source source)
    {
        if (!ArchonVersion.IsValid(version))
            throw new ArgumentException($"Invalid Archon version: {version}", nameof(version));

        archonAppLiteVersion = version;
        ArchonVersionSource = source;
    }

    public async Task<LoginResponse> LoginAsync(string email, string password, CancellationToken token = default)
    {
        using var content = new StringContent(
            JsonConvert.SerializeObject(
                new LoginRequest
                {
                    Email = email,
                    Password = password,
                    Version = ArchonAppLiteVersion,
                    ClientTime = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                },
                jsonSerializerSettings),
            Encoding.UTF8, "application/json");
        using var resp = await httpClient.PostAsync("/desktop-client/log-in", content, token);

        return await HandleResponse<LoginResponse>(resp);
    }

    public async Task LogoutAsync(CancellationToken token = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await httpClient.PostAsync("/desktop-client/log-out", content, token);

        resp.EnsureSuccessStatusCode();
    }

    public async Task RefreshTokenV2Async()
    {
        using var resp = await httpClient.PostAsync("/desktop-client/token/v2", null);

        resp.EnsureSuccessStatusCode();
    }

    public async Task<CreateReportResponse> CreateReportAsync(
        long parserVersion, long startTime, long endTime, long? guildId, string fileName, long region, long visibility,
        string description, CancellationToken token = default)
    {
        using var content = new StringContent(
            JsonConvert.SerializeObject(
                new CreateReportRequest
                {
                    ClientVersion = ArchonAppLiteVersion,
                    ParserVersion = parserVersion,
                    StartTime = startTime,
                    EndTime = endTime,
                    GuildId = guildId,
                    FileName = fileName,
                    ServerOrRegion = region,
                    Visibility = visibility,
                    ReportTagId = null,
                    Description = description,
                },
                jsonSerializerSettings),
            Encoding.UTF8, "application/json");
        using var resp = await httpClient.PostAsync("/desktop-client/create-report", content, token);

        return await HandleResponse<CreateReportResponse>(resp);
    }

    public async Task SetReportMasterTable(string reportCode, long segmentId, bool isRealTime, byte[] logfile)
    {
        var boundary = GenerateWebKitBoundary();
        using var content = new MultipartFormDataContent(boundary);

        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        content.Add(CreateStringPart("segmentId", segmentId.ToString()));
        content.Add(CreateStringPart("isRealTime", isRealTime.ToString().ToLowerInvariant()));
        content.Add(CreateFilePart("logfile", "blob", "application/zip", logfile));

        using var resp = await httpClient.PostAsync($"/desktop-client/set-report-master-table/{reportCode}", content);

        resp.EnsureSuccessStatusCode();
    }

    public async Task<AddReportSegmentResponse> AddReportSegment(
        string reportCode, byte[] logfile, long startTime, long endTime, long mythic, bool isLiveLog, bool isRealTime,
        long inProgressEventCount, long segmentId)
    {
        var boundary = GenerateWebKitBoundary();
        using var content = new MultipartFormDataContent(boundary);

        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        content.Add(CreateFilePart("logfile", "blob", "application/zip", logfile));
        content.Add(CreateStringPart("parameters", JsonConvert.SerializeObject(new AddReportSegmentRequest
        {
            StartTime = startTime,
            EndTime = endTime,
            Mythic = mythic,
            IsLiveLog = isLiveLog,
            IsRealTime = isRealTime,
            InProgressEventCount = inProgressEventCount,
            SegmentId = segmentId
        }, jsonSerializerSettings)));

        using var resp = await httpClient.PostAsync($"/desktop-client/add-report-segment/{reportCode}", content);

        return await HandleResponse<AddReportSegmentResponse>(resp);
    }

    public async Task TerminateReport(string reportCode)
    {
        var resp = await httpClient.PostAsync($"/desktop-client/terminate-report/{reportCode}", null);

        resp.EnsureSuccessStatusCode();
    }

    public async Task<string> DownloadParserScript(
        int id, bool gameContentDetectionEnabled, bool metersEnabled, bool liveFightDataEnabled, CancellationToken token = default)
    {
        // ReSharper disable once UseStringInterpolation
        var uri = string.Format(
            "{0}/desktop-client/parser?id={1}&ts={2}&gameContentDetectionEnabled={3}&metersEnabled={4}&liveFightDataEnabled={5}&gameVersionId={6}",
            BaseUrl,
            id,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            gameContentDetectionEnabled.ToString().ToLowerInvariant(),
            metersEnabled.ToString().ToLowerInvariant(),
            liveFightDataEnabled.ToString().ToLowerInvariant(),
            GameVersionId
        );
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, uri);
        requestMessage.Headers.Add("upgrade-insecure-requests", "1");
        requestMessage.Headers.Add("accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7");
        requestMessage.Headers.Add("sec-fetch-mode", "navigate");
        requestMessage.Headers.Add("sec-fetch-dest", "iframe");

        string html;
        using (var pageTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            pageTimeout.CancelAfter(ParserPageTimeout);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var resp = await httpClient.SendAsync(requestMessage, pageTimeout.Token);
                Plugin.Log.Information("[Parser] GET parser page id={0}: HTTP {1} in {2} ms", id, (int)resp.StatusCode, sw.ElapsedMilliseconds);

                resp.EnsureSuccessStatusCode();
                html = await resp.Content.ReadAsStringAsync(pageTimeout.Token);
            }
            catch (OperationCanceledException e) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Parser 頁面在 {ParserPageTimeout.TotalSeconds:0} 秒內沒有回應。", e);
            }
        }

        var doc = new HtmlDocument();

        doc.LoadHtml(html);

        var mergedScript = new StringBuilder();

        foreach (var node in doc.DocumentNode.SelectNodes("//script"))
        {
            var src = node.GetAttributeValue("src", string.Empty);

            if (src.Contains("parser-ff"))
            {
                mergedScript.AppendLine(await DownloadParserScriptFileAsync(src, token));
            }
            else if (node.InnerHtml.Contains("window.gameContentTypes")
                       || node.InnerHtml.Contains("ipcCollectFights"))
            {
                mergedScript.AppendLine(node.InnerHtml);
            }
        }

        return mergedScript.ToString();
    }

    // The parser page on cn.fflogs.com points its parser-ff script at assets.rpglogs.cn, an Alibaba CDN whose DNS
    // rotates every 60 s across mainland-China nodes. Some of those nodes silently drop connections from outside
    // China, so a download can hang with no error until it times out (Windows waits ~21 s per IP). The same files
    // are on assets.rpglogs.com (Cloudflare, identical content), so that host is tried first and the original URL
    // is kept as a fallback.
    private const string CnAssetsHost = "assets.rpglogs.cn";
    private const string GlobalAssetsHost = "assets.rpglogs.com";
    private static readonly TimeSpan ParserPageTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GlobalAssetsTimeout = TimeSpan.FromSeconds(15);
    // Long enough for the OS to give up on a couple of unreachable CDN IPs and reach a working one.
    private static readonly TimeSpan CnAssetsTimeout = TimeSpan.FromSeconds(50);

    // Host that served the last successful download; tried first next time so a second parser doesn't wait on a
    // host that just failed.
    private volatile string? lastGoodAssetsHost;

    /// <summary>
    /// The URLs to try for a parser script, in order. A script on assets.rpglogs.cn is fetched from
    /// assets.rpglogs.com first (unless .cn was the last host that worked); any other URL is used as is.
    /// </summary>
    internal static List<(Uri Url, TimeSpan Timeout)> GetParserScriptCandidates(string src, string? lastGoodHost)
    {
        var original = new Uri(src);
        if (!original.Host.Equals(CnAssetsHost, StringComparison.OrdinalIgnoreCase))
            return [(original, CnAssetsTimeout)];

        var global = new UriBuilder(original) { Host = GlobalAssetsHost }.Uri;
        var candidates = new List<(Uri, TimeSpan)> { (global, GlobalAssetsTimeout), (original, CnAssetsTimeout) };
        if (CnAssetsHost.Equals(lastGoodHost, StringComparison.OrdinalIgnoreCase))
            candidates.Reverse();
        return candidates;
    }

    private async Task<string> DownloadParserScriptFileAsync(string src, CancellationToken token)
    {
        Exception? lastError = null;

        foreach (var (url, timeout) in GetParserScriptCandidates(src, lastGoodAssetsHost))
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(timeout);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("sec-fetch-mode", "no-cors");
                request.Headers.Add("sec-fetch-dest", "script");

                using var resp = await httpClient.SendAsync(request, attempt.Token);
                Plugin.Log.Information("[Parser] GET {0}: HTTP {1} in {2} ms", url, (int)resp.StatusCode, sw.ElapsedMilliseconds);
                resp.EnsureSuccessStatusCode();

                var script = await resp.Content.ReadAsStringAsync(attempt.Token);
                if (script.Length < 10_000)
                    throw new InvalidDataException($"下載到的 parser 只有 {script.Length} 個字元，內容不完整。");

                lastGoodAssetsHost = url.Host;
                return script;
            }
            catch (Exception e) when (!token.IsCancellationRequested
                                      && e is HttpRequestException or OperationCanceledException or InvalidDataException)
            {
                lastError = e is OperationCanceledException
                                ? new TimeoutException($"{url.Host} 在 {timeout.TotalSeconds:0} 秒內沒有回應。", e)
                                : e;
                Plugin.Log.Warning("[Parser] Failed to download {0} after {1} ms: {2}", url, sw.ElapsedMilliseconds, lastError.Message);
            }
        }

        throw new HttpRequestException($"無法從任何來源下載 parser（{lastError?.Message}）", lastError);
    }

    public void Dispose()
    {
        httpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<T> HandleResponse<T>(HttpResponseMessage resp)
    {
        var content = await resp.Content.ReadAsStringAsync();
        
        try
        {
            if (resp.IsSuccessStatusCode)
            {
                return JsonConvert.DeserializeObject<T>(content)!;
            }
        
            var error = JsonConvert.DeserializeObject<ErrorMessage>(content);

            throw new DesktopClientException(error?.Message ?? "未知錯誤。");
        }
        catch (JsonReaderException e)
        {
            Plugin.Log.Error(e, "Failed to parse response as JSON: {0}", content);
            throw;
        }
    }

    private static string GenerateWebKitBoundary()
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var random = new Random();
        var boundary = new StringBuilder(38);

        boundary.Append("----WebKitFormBoundary");

        for (var i = 0; i < 16; i++)
        {
            boundary.Append(chars[random.Next(chars.Length)]);
        }

        return boundary.ToString();
    }
    
    private static StringContent CreateStringPart(string name, string value)
    {
        var content = new StringContent(value);
        
        content.Headers.ContentType = null;
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\""
        };
        
        return content;
    }
    
    private static ByteArrayContent CreateFilePart(string name, string filename, string contentType, byte[] data)
    {
        var content = new ByteArrayContent(data);
        
        content.Headers.Clear();
        content.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"{name}\"; filename=\"{filename}\"");
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        
        return content;
    }

    public class DesktopClientException(string message) : Exception(message);

    private class LoginRequest
    {
        public required string Email { get; set; }
        public required string Password { get; set; }
        public required string Version { get; set; }
        public required string ClientTime { get; set; }
    }

    private class ErrorMessage
    {
        public required string Message { get; set; }
    }

    public class User
    {
        public required ulong Id { get; set; }
        public required string UserName { get; set; }
        public required string? EmailAddress { get; set; } = null;
        public required bool IsAdmin { get; set; }
        public required List<JToken> Guilds { get; set; }
        public required List<JToken> Characters { get; set; }
        public required string Thumbnail { get; set; }
    }

    public class SelectItem
    {
        public required string Label { get; set; }
        public required long Value { get; set; }
    }

    public class GuildSelectLogo
    {
        public required string Url { get; set; }
        public required bool IsCustom { get; set; }
        public required string FallbackUrl { get; set; }
    }

    public class GuildSelectItem : SelectItem
    {
        public required GuildSelectLogo Logo { get; set; }
        public required string CssClassName { get; set; }
        public required long? RegionId { get; set; } = null;
    }

    public class EnabledFeatures
    {
        public bool NoAds { get; set; }
        public bool RealTimeLiveLogging { get; set; }
        public bool Meters { get; set; }
        public bool LiveFightData { get; set; }
        public bool TooltipAddon { get; set; }
        public bool TooltipAddonTierTwoData { get; set; }
        public bool AutoLog { get; set; }
        public bool MetersLiveParse { get; set; }
        public bool MetersRaceTheGhost { get; set; }
        public bool Video { get; set; }
        public bool CloudVideo { get; set; }
    }

    public class LoginResponse
    {
        public required User User { get; set; }
        public required EnabledFeatures EnabledFeatures { get; set; }
        public required List<GuildSelectItem> GuildSelectItems { get; set; }
        public required List<SelectItem> ReportVisibilitySelectItems { get; set; }
        public required List<SelectItem>? ReportTagSelectItems { get; set; } = null;
        public required List<SelectItem> RegionOrServerSelectItems { get; set; }
        // contentTypes, lastCharacterImport, characterImportUrl, isOnTooltipAddonWaitingList
    }
    
    private class CreateReportRequest
    {
        public required string ClientVersion { get; set; }
        public required long ParserVersion { get; set; }
        public required long StartTime { get; set; }
        public required long EndTime { get; set; }
        public required long? GuildId { get; set; }
        public required string FileName { get; set; }
        public required long ServerOrRegion { get; set; }
        public required long Visibility { get; set; }
        public required long? ReportTagId { get; set; } = null;
        public required string Description { get; set; }
    }

    public class CreateReportResponse
    {
        public required string Code { get; set; }
    }

    private class AddReportSegmentRequest
    {
        public required long StartTime { get; set; }
        public required long EndTime { get; set; }
        public required long Mythic { get; set; }
        public required bool IsLiveLog { get; set; }
        public required bool IsRealTime { get; set; }
        public required long InProgressEventCount { get; set; }
        public required long SegmentId { get; set; }
    }
    
    public class AddReportSegmentResponse
    {
        public required long NextSegmentId { get; set; }
    }
}

internal class UserAgentHandler(Func<string> userAgent, HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("user-agent");
        request.Headers.TryAddWithoutValidation("user-agent", userAgent());
        return base.SendAsync(request, cancellationToken);
    }
}

internal class RetryHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    private const int MaxRetries = 5;
    private const int ExponentialBackoffFactor = 500;
    
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpRequestException? lastException = null;
        
        for (var i = 0; i < MaxRetries; i++)
        {
            var delayMs = ExponentialBackoffFactor * Math.Pow(2, i);
            
            try
            {
                var response = await base.SendAsync(request, cancellationToken);

                if (response.StatusCode < HttpStatusCode.InternalServerError || i == MaxRetries - 1)
                    return response;
                
                Plugin.Log.Warning($"Failed to make a request due to HTTP server error {response.StatusCode}, retrying in {delayMs}ms.");
            }
            catch (HttpRequestException e)
            {
                if (i == MaxRetries - 1)
                    // already on last attempt, skip the wait
                    throw;

                lastException = e;
                Plugin.Log.Warning(e, $"Failed to make a request due to a network error, retrying in {delayMs}ms.");
            }
            
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken);
        }

        if (lastException != null)
            throw lastException;

        throw new DesktopClient.DesktopClientException(
            "Failed to make a request, but there was no error recorded.");
    }
}
