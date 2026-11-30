using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState;
using Dalamud.Game.DutyState;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Utility;
using FFLogsUploaderPlugin.FFLogs;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Lumina.Extensions;
// ReSharper disable InconsistentNaming

namespace FFLogsUploaderPlugin;

public class FFLogsManager : IAsyncDisposable
{
    private readonly Plugin plugin;
    internal readonly DesktopClient DesktopClient = new();
    private readonly LogParser LogParser = new();
    private readonly LogParser MetersLogParser = new(2);
    internal DesktopClient.LoginResponse? User { get; private set; }
    
    internal AggregateException? LoginError { get; private set; }
    internal bool IsLoggingIn { get; private set; }
    internal AggregateException? ParsersError { get; private set; }
    internal DateTime? ParsersLoadingSince { get; private set; }
    internal bool ParsersReady => LogParser.Started && MetersLogParser.Started;
    
    private CancellationTokenSource? liveLogCts;
    private Task? liveLogTask;
    private volatile bool isStoppingLiveLogging;
    private readonly Progress<string> liveLogProgress;
    
    public bool IsLiveLogging => liveLogTask is { IsCompleted: false };
    
    public event EventHandler? LiveLoggingStarted;
    public event EventHandler<string>? LiveLoggingReportCreated;
    public event EventHandler<string>? LiveLoggingProgress;
    public event EventHandler<AggregateException?>? LiveLoggingEnded;

    private CancellationTokenSource? monitorCts;
    private Task? monitorTask;
    internal bool IsMonitoringActive => monitorTask is { IsCompleted: false };
    internal TimeSpan FightDuration { get; private set; } = TimeSpan.Zero;
    internal TimeSpan SegmentDuration { get; private set; } = TimeSpan.Zero;
    
    public FFLogsManager(Plugin plugin)
    {
        this.plugin = plugin;
        
        liveLogProgress = new Progress<string>();
        liveLogProgress.ProgressChanged += (_, s) => OnLiveLoggingProgress(s);
        
        Plugin.ClientState.ZoneInit += OnZoneInit;
        Plugin.DutyState.DutyWiped += OnDutyWipe;
    }

    public Task InitAsync(CancellationToken token = default)
    {
        return Task.Run(async () =>
        {
            await ResolveArchonVersionAsync(token);
            await LoginFromConfigurationAsync(token);
            Plugin.Log.Information("[Init] Automatic login finished: LoggedIn={0}", User != null);

            if (User != null)
                await StartParsersAsync(false, true, true, token);

            if (plugin.Configuration.EngageTimerPerPhase && MetersLogParser.Started)
                _ = StartMetersLogCollectionAsync();
        }, token);
    }
    
    private async Task ResolveArchonVersionAsync(CancellationToken token)
    {
        var (version, source) = await ArchonVersion.ResolveAsync(plugin.Configuration.LastArchonVersion, token);
        DesktopClient.SetArchonVersion(version, source);
        Plugin.Log.Information("[Archon] Using ArchonAppLite/{0} (source: {1})", version, source);

        if (source == ArchonVersion.Source.Aur && plugin.Configuration.LastArchonVersion != version)
        {
            plugin.Configuration.LastArchonVersion = version;
            plugin.Configuration.Save();
        }
    }

    /// <summary>
    /// Hint shown when the parser cannot be loaded. The usual cause is an unreachable FF Logs CDN node, which clears
    /// up on its own within minutes; a rejected (outdated) Archon version is the rarer, persistent case.
    /// </summary>
    internal string ParserFailureHint
    {
        get
        {
            var source = DesktopClient.ArchonVersionSource switch
            {
                ArchonVersion.Source.Aur => "線上查詢",
                ArchonVersion.Source.Cached => "上次查詢的快取，這次線上查詢失敗",
                _ => "內建預設值，線上查詢失敗",
            };
            return "通常是連到 FF Logs 的下載伺服器不穩定，等 1～2 分鐘後重新啟用外掛再試。"
                   + $"若一直失敗，可能是送出的 Archon 版本（ArchonAppLite/{DesktopClient.ArchonAppLiteVersion}，來源：{source}）"
                   + "已不被接受，請回報或更新外掛。";
        }
    }

    public async ValueTask DisposeAsync()
    {
        StopLiveLogging();
        StopMetersLogCollection();

        if (liveLogTask is { IsCompleted: false } llTask)
        {
            try
            {
                await llTask;
            }
            catch (Exception e)
            {
                Plugin.Log.Error(e, "Error occured waiting for live logging to finish at plugin shutdown");
            }
            finally
            {
                llTask.Dispose();
                liveLogTask = null;
            }
        }

        Plugin.DutyState.DutyWiped -= OnDutyWipe;
        Plugin.ClientState.ZoneInit -= OnZoneInit;
        User = null;

        MetersLogParser.Dispose();
        LogParser.Dispose();
        DesktopClient.Dispose();
        
        GC.SuppressFinalize(this);
    }
    
    internal async Task<DesktopClient.LoginResponse> LoginAsync(
        string email, string password, bool automaticLogin, CancellationToken token = default)
    {
        IsLoggingIn = true;
        LoginError = null;
        try
        {
            if (email.IsNullOrWhitespace())
                throw new ArgumentException("email cannot be empty", nameof(email));

            if (password.IsNullOrWhitespace())
                throw new ArgumentException("password cannot be empty", nameof(password));

            User = await DesktopClient.LoginAsync(email, password, token);

            if (automaticLogin)
            {
                plugin.Configuration.FfLogsEmail = email;
                plugin.Configuration.FfLogsPassword = password;
            }
            else
            {
                plugin.Configuration.FfLogsEmail = string.Empty;
                plugin.Configuration.FfLogsPassword = string.Empty;
            }

            plugin.Configuration.FfLogsAutomaticLogin = automaticLogin;
            plugin.Configuration.Save();

            return User;
        }
        catch (Exception e)
        {
            LoginError = new AggregateException(e);
            throw;
        } 
        finally
        {
            IsLoggingIn = false;
        }
    }
    
    internal async Task<DesktopClient.LoginResponse?> LoginFromConfigurationAsync(CancellationToken token = default)
    {
        if (!plugin.Configuration.FfLogsAutomaticLogin)
            return null;

        return await LoginAsync(
                   plugin.Configuration.FfLogsEmail,
                   plugin.Configuration.FfLogsPassword,
                   plugin.Configuration.FfLogsAutomaticLogin,
                   token);
    }
    
    internal async Task LogoutAsync(CancellationToken token = default)
    {
        try
        {
            await DesktopClient.LogoutAsync(token);
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "Logout failed");
            throw;
        }
        finally
        {
            User = null;
        
            plugin.Configuration.FfLogsEmail = string.Empty;
            plugin.Configuration.FfLogsPassword = string.Empty;
            plugin.Configuration.FfLogsAutomaticLogin = false;
            plugin.Configuration.Save();
        }
    }
    
    internal Task StartParsersAsync(
        bool gameContentDetectionEnabled, bool metersEnabled, bool liveFightDataEnabled, CancellationToken token = default)
    {
        ParsersError = null;
        ParsersLoadingSince = DateTime.UtcNow;

        return Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Plugin.Log.Information("[Parser] Downloading parser {0}", LogParser.Id);
            var script = await DesktopClient.DownloadParserScript(
                             LogParser.Id, gameContentDetectionEnabled, false, false, token);
            Plugin.Log.Information("[Parser] Downloaded parser {0}: {1} chars in {2} ms", LogParser.Id, script.Length, sw.ElapsedMilliseconds);
            var script2 = await DesktopClient.DownloadParserScript(
                              MetersLogParser.Id, gameContentDetectionEnabled, metersEnabled, liveFightDataEnabled,
                              token);
            Plugin.Log.Information("[Parser] Downloaded parser {0}: {1} chars in {2} ms", MetersLogParser.Id, script2.Length, sw.ElapsedMilliseconds);

            await LogParser.StartAsync(gameContentDetectionEnabled, false, false, script, token);
            Plugin.Log.Information("[Parser] Started parser {0} in {1} ms", LogParser.Id, sw.ElapsedMilliseconds);
            await MetersLogParser.StartAsync(gameContentDetectionEnabled, metersEnabled, liveFightDataEnabled, script2,
                                             token);
            Plugin.Log.Information("[Parser] Started parser {0} in {1} ms", MetersLogParser.Id, sw.ElapsedMilliseconds);
        }, token).ContinueWith(t =>
        {
            // An OperationCanceledException (e.g. the 60s download timeout) leaves the task Canceled, not
            // Faulted, so t.Exception is null. Surface it as an error instead of loading forever.
            var error = t.Exception
                        ?? (t.IsCanceled
                                ? new AggregateException(new TimeoutException("Parser 載入逾時或被取消。"))
                                : null);
            if (error != null)
            {
                Plugin.Log.Error(error, "Failed to start parsers ({0})", ParserFailureHint);
                Plugin.NotificationManager.AddNotification(new Notification
                {
                    Type = NotificationType.Error,
                    Title = "FF Logs parser 載入失敗",
                    Content = ParserFailureHint,
                    MinimizedText = "FF Logs parser 載入失敗",
                    Minimized = false,
                });
            }
            return ParsersError = error;
        });
    }
    
    private Task StartLiveLoggingAsync(string logFolder,
                                        long region,
                                        long visibility,
                                        long? guildId = null,
                                        string description = "",
                                        bool includeEntireFileInReport = false)
    {
        if (liveLogCts is { IsCancellationRequested: false })
            throw new InvalidOperationException("即時紀錄已在執行中。");
        
        liveLogCts = new CancellationTokenSource();
        liveLogTask = Task.Run(async () =>
        {
            if (logFolder.IsNullOrWhitespace())
                throw new ArgumentException("請指定紀錄檔資料夾。", nameof(logFolder));

            if (!Directory.Exists(logFolder))
                throw new ArgumentException("指定的紀錄檔資料夾不存在，或不是資料夾。", nameof(logFolder));
            
            OnLiveLoggingStarted();
            
            // This is a bit of a hack, but since we do a lot of serialization between the log parser in V8 and the
            // .NET code, there is a lot of GC pressure. While this has also been alleviated with changes in other places,
            // setting this to SustainedLowLatency during live logging prevents the game from stuttering badly during
            // live logging, should bad come to worse.
            // TODO: Make this a configurable option.
            var oldLatencyMode = GCSettings.LatencyMode;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

            try
            {
                var logUploader = new LogUploader(DesktopClient, LogParser);

                await logUploader.StartLiveLogAsync(logFolder, region, visibility, guildId, description,
                                                    includeEntireFileInReport, liveLogProgress,
                                                    OnLiveLoggingReportCreated,
                                                    liveLogCts.Token);
            } 
            finally
            {
                GCSettings.LatencyMode = oldLatencyMode;
            }
        }).ContinueWith(task => OnLiveLoggingEnded(task.Exception));

        return liveLogTask;
    }

    internal Task StartLiveLoggingAsync(string description = "", bool includeEntireFileInReport = false)
    {
        var guildId = plugin.Configuration.SelectedGuildValue;

        return StartLiveLoggingAsync(plugin.Configuration.LiveLogFolder,
                                     plugin.Configuration.SelectedRegionValue,
                                     plugin.Configuration.SelectedVisibilityValue,
                                     guildId == -1 ? null : guildId,
                                     description, includeEntireFileInReport);
    }
    
    internal void StopLiveLogging()
    {
        liveLogCts?.Cancel();
        liveLogCts?.Dispose();
        liveLogCts = null;
    }

    protected virtual void OnLiveLoggingStarted()
    {
        LiveLoggingStarted?.Invoke(this, EventArgs.Empty);
    }
    
    protected virtual void OnLiveLoggingReportCreated(string reportCode)
    {
        LiveLoggingReportCreated?.Invoke(this, reportCode);
    }

    protected virtual void OnLiveLoggingProgress(string progress)
    {
        LiveLoggingProgress?.Invoke(this, progress);
    }

    protected virtual void OnLiveLoggingEnded(AggregateException? exception)
    {
        LiveLoggingEnded?.Invoke(this, exception);
    }

    internal Task StartMetersLogCollectionAsync()
    {
        monitorCts = new CancellationTokenSource();
        return monitorTask = Task.Run(async () =>
         {
             var liveLogFolder = plugin.Configuration.LiveLogFolder;

             if (liveLogFolder.IsNullOrWhitespace() || !Directory.Exists(liveLogFolder))
                 return;
             
             Plugin.Log.Debug("Starting meters log collection, LogFolder={LogFolder}", liveLogFolder);

             var logReader = new DirectoryLogReader(liveLogFolder);
             var lastCollect = DateTime.MinValue;

             await MetersLogParser.ClearAsync();
             await MetersLogParser.SetLiveLoggingStartTimeAsync(
                 DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

             await foreach (var chunk in logReader.IterateChunksAsync(token: monitorCts.Token))
             {
                 if (chunk == null)
                     continue;
                 
                 await MetersLogParser.ParseLinesAsync(
                     chunk.Lines, plugin.Configuration.SelectedRegionValue, [], false,
                     chunk.EndPosition);

                 var current = DateTime.UtcNow;

                 if (current - lastCollect < TimeSpan.FromMilliseconds(500))
                     continue;

                 lastCollect = current;
                 var meters = await MetersLogParser.CollectMetersAsync();
                 var fight = meters.Fights.LastOrDefault();

                 if (fight is null or { Segments: [] })
                     continue;
                     
                 var segment = fight.Segments.MaxBy(s => s.StartTime);

                 // Plugin.Log.Debug("[LogUploader] Zone={ZoneName} ", segment?.Zone.Name);

                 if (segment is not { State: "inprogress" })
                     continue;
                     
                 var segmentStartTime = DateTimeOffset
                     .FromUnixTimeMilliseconds(segment.StartTime)
                     .LocalDateTime;
                 var combatStart = plugin.EngageTimer.CombatStart;

                 if (segmentStartTime <= combatStart)
                     continue;

                 Plugin.Log.Debug("EngageTimer: CombatStart Original={OriginalStart} Override={OverrideStart}",
                     combatStart, segmentStartTime);
                 plugin.EngageTimer.CombatStart = segmentStartTime;
                 plugin.EngageTimer.CombatEnd =
                     new DateTime(Math.Max(segmentStartTime.Ticks, DateTime.Now.Ticks));
                 plugin.EngageTimer.InCombat = true;
             }
         }, monitorCts.Token)
         .ContinueWith(t =>
         {
             if (t.Exception is { } e)
                 Plugin.Log.Error(e, "Meters log collection failed");
         }, monitorCts.Token);
    }

    internal void StopMetersLogCollection()
    {
        monitorCts?.Cancel();
        monitorCts?.Dispose();
        monitorCts = null;
    }
    
    internal Task<string> UploadLogFileAsync(
        string logFilePath,
        long region,
        long visibility,
        long? guildId = null,
        string description = "",
        List<LogParser.ScannedRaid>? raidsToUpload = null,
        IProgress<string>? progress = null)
    {
        var logUploader = new LogUploader(DesktopClient, LogParser);
        
        return logUploader.UploadLogFileAsync(logFilePath, region, visibility, guildId, description, raidsToUpload, progress);
    }

    internal static async Task SplitLogFileAsync(string logFilePathToSplit, bool groupSameContent, IProgress<string>? progress = null)
    {
        string? firstLogLine;
        await using (var fs = new FileStream(logFilePathToSplit, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using var sr = new StreamReader(fs);
            firstLogLine = await sr.ReadLineAsync();
        }

        if (firstLogLine == null)
        {
            throw new SplitLogException("紀錄檔是空的。");
        }

        var splitTimestamp = firstLogLine.Split("|").ElementAtOrDefault(1);

        if (splitTimestamp == null)
        {
            throw new SplitLogException("紀錄檔格式不正確：第一行沒有時間戳記。");
        }

        uint lastZoneId = 0;
        uint lastContentFinderId = 0; 
        var headerLines = new List<string>();
        await using var fs2 = new FileStream(logFilePathToSplit, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr2 = new StreamReader(fs2);
        var splitFile = new FileStream(
            Path.Combine(Path.GetDirectoryName(logFilePathToSplit)!,
                         $"Split-{Path.GetFileNameWithoutExtension(logFilePathToSplit)}-{splitTimestamp.Replace(":", "")}.log"),
            FileMode.Create,
            FileAccess.Write,
            FileShare.None
        );
        var splitFileStreamWriter = new StreamWriter(splitFile);
        var lineNumber = 0L;

        while (await sr2.ReadLineAsync() is { } line)
        {
            lineNumber++;
            progress?.Report($"正在讀取第 {lineNumber} 行");
            
            var lineSplit = line.Split("|");
            var eventIdStr = lineSplit.ElementAtOrDefault(0);
            var timestamp = lineSplit.ElementAtOrDefault(1);

            if (eventIdStr == null || timestamp == null || !int.TryParse(eventIdStr, CultureInfo.InvariantCulture, out var eventId))
            {
                throw new SplitLogException($"紀錄檔格式不正確：第 {lineNumber} 行缺少事件 ID 或時間戳記，或事件 ID 不是有效的數字");
            }

            if (eventId == 253)
                headerLines.Clear();
            
            if (eventId == 253 || eventId == 250 || (eventId == 251 && line.Contains("DeucalionClient")))
                headerLines.Add(line);

            var shouldSplitLog = false;

            if (eventId == 1)
            {
                if (!uint.TryParse(lineSplit.ElementAtOrDefault(2), NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out var zoneId))
                {
                    throw new SplitLogException($"紀錄檔格式不正確：第 {lineNumber} 行的區域 ID 無效");
                }

                if (groupSameContent)
                {
                    // If the user wants to group consecutive instanced raids together (regardless of in-between zones)
                    // then we need to check what instanced raid this zone belongs to and compare it against the last value
                    var contentFinderCondition = Plugin.DataManager
                        .GetExcelSheet<ContentFinderCondition>()
                        .FirstOrNull(cfc => cfc.TerritoryType.RowId == zoneId);

                    if (contentFinderCondition != null)
                    {
                        shouldSplitLog = lastContentFinderId != 0 && contentFinderCondition.Value.RowId != lastContentFinderId;
                        lastContentFinderId = contentFinderCondition.Value.RowId;
                    }
                }
                else
                {
                    shouldSplitLog = lastZoneId != 0 && zoneId != lastZoneId;
                    lastZoneId = zoneId;
                }
            }
            else
            {
                shouldSplitLog = DateTime.TryParse(splitTimestamp, null, DateTimeStyles.RoundtripKind,
                                                   out var splitDateTime)
                                 && DateTime.TryParse(timestamp, null, DateTimeStyles.RoundtripKind,
                                                      out var currentDateTime)
                                 && currentDateTime.Subtract(splitDateTime).TotalSeconds >= 14400.0;
            }

            if (shouldSplitLog)
            {
                await splitFileStreamWriter.DisposeAsync();
                await splitFile.DisposeAsync();

                splitTimestamp = timestamp;
                splitFile = new FileStream(
                    Path.Combine(Path.GetDirectoryName(logFilePathToSplit)!,
                                 $"Split-{Path.GetFileNameWithoutExtension(logFilePathToSplit)}-{splitTimestamp.Replace(":", "")}.log"),
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None
                );
                splitFileStreamWriter = new StreamWriter(splitFile);

                foreach (var headerLine in headerLines)
                {
                    await splitFileStreamWriter.WriteAsync(headerLine);
                    await splitFileStreamWriter.WriteAsync("\n");
                }
            }
            
            await splitFileStreamWriter.WriteAsync(line);
            await splitFileStreamWriter.WriteAsync("\n");
        }
    }

    internal Task<long> GetParserVersionAsync() => LogParser.GetParserVersionAsync();
    internal Task CallWipeAsync() => LogParser.CallWipeAsync();
    
    // ZoneInit
    // - Valid duty and live logging is not active -> start live logging
    // - No duty and live logging is active -> stop live logging
    private void OnZoneInit(ZoneInitEventArgs args)
    {
        ContentFinderCondition? cfCondition = args.ContentFinderCondition;
        TerritoryType? territoryType = args.TerritoryType;

        if (territoryType is null or { IsPvpZone: true })
        {
            Plugin.Log.Debug("Ignoring unknown territory or PvP zone (RowId={0})", territoryType?.RowId ?? 0L);
            return;
        }
        
        unsafe
        {
            var cf = ContentsFinder.Instance();
            ContentsFinderQueueInfo* cfQueueInfo;

            if (
                cf != null && (cfQueueInfo = cf->GetQueueInfo()) != null
                           && (cfQueueInfo->PoppedContentIsUnrestrictedParty ||
                               cfQueueInfo->PoppedContentIsExplorerMode)
            )
            {
                Plugin.Log.Debug("Ignoring automatic live logging for unrestricted parties/explorer mode");
                return;
            }
        }
        
        // To automatically start live logging:
        // - User must enable the option
        // - The parser has been successfully loaded
        // - Is not already live logging
        // - Duty has not started (should handle mid-duty joins)
        // - Valid content type for parsing
        //   - https://exd.camora.dev/sheet/ContentType
        //   - 1 = Dungeons, 3 = Trials, 4 = Raids, 6 = Ultimate Raids, 7 = Chaotic Alliance Raid
        if (plugin.Configuration.StartLiveLoggingWhenDutyStarts
            && LogParser.Started
            && !IsLiveLogging
            && !Plugin.DutyState.IsDutyStarted
            && cfCondition?.ContentType.ValueNullable is { Unknown2: 1 or 3 or 4 or 6 or 7 })
        {
            StartLiveLoggingAsync();
        }
        else if (plugin.Configuration.StopLiveLoggingWhenDutyEnds
                 && LogParser.Started
                 && IsLiveLogging
                 && !isStoppingLiveLogging
                 && cfCondition is null or { RowId: 0 })
        {
            isStoppingLiveLogging = true;
            
            Task.Run(async () =>
            {
                Plugin.ChatGui.Print("[FF Logs Uploader] 副本已結束，5 秒後停止即時紀錄。");
                await Task.Delay(TimeSpan.FromSeconds(5));
                StopLiveLogging();
                isStoppingLiveLogging = false;
                Plugin.ChatGui.Print("[FF Logs Uploader] 即時紀錄已停止。");
            });
        }
    }

    private void OnDutyWipe(object? sender, ushort territory)
    {
        if (plugin.Configuration.AutomaticallyCallDutyWipe && LogParser.Started && IsLiveLogging)
            Task.Run(LogParser.CallWipeAsync).ContinueWith(task =>
            {
                if (task.Exception == null)
                {
                    Plugin.NotificationManager.AddNotification(new Notification
                    {
                        Type = NotificationType.Success,
                        Title = "已自動判定滅團。",
                        MinimizedText = "已自動判定滅團。",
                        Minimized = true,
                    });
                    return;
                }
                
                Plugin.Log.Error(task.Exception, "Failed to automatically call a wipe");
                Plugin.NotificationManager.AddNotification(new Notification
                {
                    Type = NotificationType.Error,
                    Title = "自動判定滅團失敗",
                    Content = "請使用 /callwipe 手動判定滅團，詳細資訊請查看 /xllog。",
                    MinimizedText = "自動判定滅團失敗",
                    Minimized = false,
                });
            });
    }
}
