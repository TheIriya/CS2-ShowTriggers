using System.ComponentModel;
using System.Diagnostics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace CS2ShowTriggers;

public sealed partial class CS2ShowTriggersPlugin
{
    // Source 2 uses 14-bit networked entity indices. Leave room for gameplay entities.
    private const int NetworkedEntitySlots = 1 << 14;
    private const int NetworkedEntityReserve = 256;
    private readonly Dictionary<int, CEnvBeam> _staticClipBeams = [];
    private readonly Queue<int> _pendingStaticClips = [];
    private StaticClipGeometry? _staticClips;
    private string? _clipMapName;
    private string? _clipSelectedWorkshopId;
    private MountedWorkshopMap? _mountedWorkshopMap;
    private CancellationTokenSource? _clipLoadCancellation;
    private Task<StaticClipGeometry>? _clipLoad;
    private ClipLoadProgress? _clipProgress;
    private bool _staticClipCapacityChecked;
    private string? _staticClipDrawFailure;
    private CounterStrikeSharp.API.Modules.Timers.Timer? _clipTimer;
    private string _clipLoadStatus = "尚未读取";
    private ChatTone _clipStatusTone = ChatTone.Info;

    private void OnClipExtractCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command)) return;

        var requestedId = command.ArgCount == 2 ? command.GetArg(1) : null;
        if (command.ArgCount > 2 || (requestedId is not null && !MapVpkLocator.IsWorkshopId(requestedId)))
        {
            Reply(caller, command, "用法：css_showtriggers_clip_extract [WorkshopID]", ChatTone.Warning);
            return;
        }

        StartClipExtraction(force: true, requestedId);
        ReplyClipLoad(caller, command);
    }

    private void EnsureStaticClipDisplay(CCSPlayerController? caller, CommandInfo command)
    {
        if (_staticClips is null && _clipLoad is null) StartClipExtraction(force: false);
        ReplyClipLoad(caller, command);
    }

    private void ReplyClipLoad(CCSPlayerController? caller, CommandInfo command)
    {
        if (_clipProgress is { } progress && caller is not null)
        {
            if (progress.Subscribers.Count == 0)
            {
                progress.LastReportedStage = progress.Stage;
                progress.LastReportedAt = progress.Elapsed;
            }
            progress.Subscribers.Add(caller.SteamID);
            Reply(caller, command, progress.Message);
            return;
        }

        Reply(caller, command, StaticClipStatus(), _staticClipDrawFailure is null ? _clipStatusTone : ChatTone.Warning);
    }

    private HookResult OnClipServerSpawn(EventServerSpawn gameEvent, GameEventInfo _)
    {
        var map = gameEvent.Mapname;
        var addons = gameEvent.Addonname;
        if (string.IsNullOrWhiteSpace(map) || string.IsNullOrWhiteSpace(addons)) return HookResult.Continue;
        var ids = addons.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(MapVpkLocator.IsWorkshopId).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return HookResult.Continue;
        if (_mountedWorkshopMap is { } previous && MapVpkLocator.SameMap(previous.Map, map) && previous.Ids.SequenceEqual(ids))
            return HookResult.Continue;

        _mountedWorkshopMap = new MountedWorkshopMap(map, ids);
        if (_clipMapName is { } current && MapVpkLocator.SameMap(current, map)
            && _clipSelectedWorkshopId is null && _clipProgress?.WorkshopId is null)
        {
            StartClipExtraction(_clipProgress?.Forced ?? false, mountInfoChanged: true);
        }

        return HookResult.Continue;
    }

    private void StartClipExtraction(bool force, string? requestedWorkshopId = null, bool mountInfoChanged = false)
    {
        var previous = _clipProgress;
        var workshopId = requestedWorkshopId ?? _clipSelectedWorkshopId;
        if (previous is not null && !mountInfoChanged)
        {
            var newWorkshopId = requestedWorkshopId is not null && requestedWorkshopId != previous.WorkshopId;
            var bypassCache = force && !previous.Forced
                && previous.Stage is ClipExtractionStage.LocatingVpk or ClipExtractionStage.ReadingCache;
            if (!newWorkshopId && !bypassCache) return;
        }

        var map = _clipMapName ?? Server.MapName;
        if (string.IsNullOrWhiteSpace(map))
        {
            _clipLoadStatus = "当前地图尚未就绪";
            _clipStatusTone = ChatTone.Warning;
            return;
        }
        var directory = ModuleDirectory;
        if (!File.Exists(ClipExtractorClient.ExecutablePath(directory)))
        {
            _clipLoadStatus = "未安装提取器";
            _clipStatusTone = ChatTone.Warning;
            return;
        }

        _clipMapName = map;
        var mountedIds = _mountedWorkshopMap is { } mounted && MapVpkLocator.SameMap(map, mounted.Map)
            ? mounted.Ids : [];
        CancelClipLoad();
        var gameDirectory = Server.GameDirectory;
        _clipLoadCancellation = new CancellationTokenSource();
        var token = _clipLoadCancellation.Token;
        var progress = new ClipLoadProgress(force, workshopId);
        if (previous is not null) progress.Subscribers.UnionWith(previous.Subscribers);
        _clipProgress = progress;
        _clipStatusTone = ChatTone.Info;
        _clipLoad = Task.Run(
            () => ClipExtractorClient.Load(directory, gameDirectory, map, force, token,
                stage => progress.Stage = stage, mountedIds, workshopId), token);
        EnsureClipTimer();
    }

    private void EnsureClipTimer() =>
        _clipTimer ??= AddTimer(0.5f, UpdateStaticClips, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);

    private void UpdateStaticClips()
    {
        if (_clipLoad is { IsCompleted: true } load)
        {
            var progress = _clipProgress!;
            _clipProgress = null;
            _clipLoad = null;
            _clipLoadCancellation?.Dispose();
            _clipLoadCancellation = null;
            if (load.IsCompletedSuccessfully)
            {
                ClearStaticClipDrawing();
                _staticClips = load.Result;
                _clipSelectedWorkshopId = progress.WorkshopId;
                _clipLoadStatus = $"已就绪{progress.WorkshopLabel}，用时 {progress.Elapsed.TotalSeconds:0.0} 秒";
                _clipStatusTone = ChatTone.Success;
                Logger.LogInformation("Loaded {Count} static Clip edges ({Types}).",
                    _staticClips.Edges.Length, string.Join(", ", _staticClips.Types));
                RefreshStaticClipVisibility();
                StartPendingWork();
                NotifyClipSubscribers(progress,
                    $"静态 Clip：{_clipLoadStatus}，载入 {_staticClips.Edges.Length} 条线段。", ChatTone.Success);
            }
            else
            {
                var error = load.Exception?.GetBaseException();
                var reason = error switch
                {
                    AmbiguousWorkshopMapException ambiguous => FormatWorkshopConflict(ambiguous),
                    TimeoutException => "解析超时",
                    FileNotFoundException => "找不到地图 VPK 或提取器文件",
                    Win32Exception => "无法启动提取器",
                    _ => "解析失败"
                };
                var detail = _staticClips is null ? "详见服务端日志" : "已保留现有数据，详见服务端日志";
                _clipLoadStatus = $"{reason}，用时 {progress.Elapsed.TotalSeconds:0.0} 秒，{detail}";
                _clipStatusTone = ChatTone.Error;
                Logger.LogWarning(error, "Could not load static Clip geometry.");
                NotifyClipSubscribers(progress, StaticClipStatus(), ChatTone.Error);
            }
        }
        else if (_clipProgress is { Subscribers.Count: > 0 } progress)
        {
            var stage = progress.Stage;
            var elapsed = progress.Elapsed;
            if (stage != progress.LastReportedStage || elapsed - progress.LastReportedAt >= TimeSpan.FromSeconds(5))
            {
                progress.LastReportedStage = stage;
                progress.LastReportedAt = elapsed;
                NotifyClipSubscribers(progress, progress.Message, ChatTone.Info);
            }
        }

        if (_clipLoad is null) StopClipTimer();
    }

    private void RefreshStaticClipVisibility(bool repair = false)
    {
        if (!_enabled || !_categories["clip"].Enabled)
        {
            ClearStaticClipDrawing();
            return;
        }

        if (_staticClips is not { Edges.Length: > 0 } geometry || _staticClipDrawFailure is not null) return;
        if (repair)
        {
            foreach (var (index, beam) in _staticClipBeams)
            {
                if (!beam.IsValid) _staticClipBeams.Remove(index);
            }
            _pendingStaticClips.Clear();
        }

        if (_pendingStaticClips.Count != 0 || _staticClipBeams.Count == geometry.Edges.Length) return;
        if (geometry.Edges.Length > NetworkedEntitySlots - NetworkedEntityReserve)
        {
            StopStaticClipDrawing("全图线段数超过引擎可用的网络实体容量");
            return;
        }

        _staticClipCapacityChecked = false;
        for (var index = 0; index < geometry.Edges.Length; index++)
        {
            if (!_staticClipBeams.ContainsKey(index)) _pendingStaticClips.Enqueue(index);
        }
    }

    private void DrawPendingStaticClips(int remainingBudget)
    {
        if (remainingBudget <= 0 || _pendingStaticClips.Count == 0 || _staticClips is not { } geometry) return;
        if (!_staticClipCapacityChecked)
        {
            if (_pendingRemovals.Count != 0) return;
            var occupied = Utilities.GetAllEntities().Count(entity => entity.Index < NetworkedEntitySlots);
            var available = Math.Max(0, NetworkedEntitySlots - NetworkedEntityReserve - occupied);
            if (_pendingStaticClips.Count > available)
            {
                StopStaticClipDrawing($"当前网络实体槽位不足，需要 {_pendingStaticClips.Count} 个，可用 {available} 个");
                return;
            }
            _staticClipCapacityChecked = true;
        }

        for (var drawn = 0; drawn < remainingBudget && _pendingStaticClips.TryDequeue(out var index); drawn++)
        {
            if (CreateBeam(geometry.Edges[index], _categories["clip"].Color, OutlineWidth) is not { } beam)
            {
                StopStaticClipDrawing("引擎创建 Beam 失败");
                return;
            }
            _staticClipBeams.Add(index, beam);
        }
    }

    private void StopStaticClipDrawing(string reason)
    {
        _pendingStaticClips.Clear();
        _staticClipDrawFailure = reason;
        Logger.LogWarning("Stopped static Clip drawing after {Drawn}/{Total} edges. {Reason}",
            _staticClipBeams.Count, _staticClips?.Edges.Length, reason);
    }

    private void ClearStaticClipDrawing()
    {
        _staticClipCapacityChecked = false;
        _staticClipDrawFailure = null;
        _pendingStaticClips.Clear();
        foreach (var beam in _staticClipBeams.Values) _pendingRemovals.Enqueue(beam);
        _staticClipBeams.Clear();
    }

    private void ResetStaticClips()
    {
        StopClipTimer();
        CancelClipLoad();
        ClearStaticClipDrawing();
        _staticClips = null;
        _clipSelectedWorkshopId = null;
        _clipLoadStatus = "尚未读取";
        _clipStatusTone = ChatTone.Info;
    }

    private void CancelClipLoad()
    {
        _clipLoadCancellation?.Cancel();
        _clipLoadCancellation?.Dispose();
        _clipLoadCancellation = null;
        ForgetStaticClipTask(_clipLoad);
        _clipLoad = null;
        _clipProgress = null;
    }

    private void StopClipTimer()
    {
        _clipTimer?.Kill();
        _clipTimer = null;
    }

    private static void ForgetStaticClipTask(Task? task)
    {
        if (task is not null)
            _ = task.ContinueWith(failed => { _ = failed.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private string StaticClipStatus()
    {
        if (_clipProgress is { } progress) return progress.Message;
        if (_staticClips is not { } geometry) return $"静态 Clip：{_clipLoadStatus}。";
        var types = geometry.Types.Length == 0 ? "无" : string.Join(", ", geometry.Types);
        var drawing = _staticClipDrawFailure is { } reason ? $"绘制停止（{reason}）" : $"待画 {_pendingStaticClips.Count} 条";
        return $"静态 Clip：{_clipLoadStatus}，{types}，共 {geometry.Edges.Length} 条，已画 {_staticClipBeams.Count} 条，{drawing}。";
    }

    private static void NotifyClipSubscribers(ClipLoadProgress progress, string message, ChatTone tone)
    {
        if (progress.Subscribers.Count == 0) return;
        foreach (var player in Utilities.GetPlayers())
        {
            if (player.IsValid && progress.Subscribers.Contains(player.SteamID) && IsAdmin(player))
                PrintColoredChat(player, message, tone);
        }
    }

    private static string FormatWorkshopConflict(AmbiguousWorkshopMapException error)
    {
        var ids = string.Join("、", error.WorkshopIds.Take(4));
        if (error.WorkshopIds.Count > 4) ids += " 等";
        return $"{error.MapName} 有同名 Workshop 地图（{ids}），请用 !showtriggers_clip_extract <ID>";
    }

    private sealed record MountedWorkshopMap(string Map, string[] Ids);

    private sealed class ClipLoadProgress(bool force, string? workshopId)
    {
        private readonly long _startedAt = Stopwatch.GetTimestamp();

        public bool Forced { get; } = force;
        public string? WorkshopId { get; } = workshopId;
        public string WorkshopLabel => WorkshopId is { } id ? $"（Workshop {id}）" : "";
        public volatile ClipExtractionStage Stage;
        public HashSet<ulong> Subscribers { get; } = [];
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startedAt);
        public ClipExtractionStage LastReportedStage { get; set; }
        public TimeSpan LastReportedAt { get; set; }

        public string Message
        {
            get
            {
                var detail = Stage switch
                {
                    ClipExtractionStage.ReadingCache => "读取缓存",
                    ClipExtractionStage.OpeningVpk => "打开 VPK",
                    ClipExtractionStage.ReadingPhysics => "读取地图碰撞",
                    ClipExtractionStage.ExtractingEdges => "提取 Clip 线段",
                    ClipExtractionStage.WritingJson => "保存 JSON",
                    ClipExtractionStage.ValidatingJson => "校验 JSON",
                    _ => "定位地图 VPK"
                };
                var action = Forced ? "正在重新解析 VPK" : "正在加载";
                return $"静态 Clip：{action}{WorkshopLabel}，{detail}，已用 {Elapsed.TotalSeconds:0.0} 秒。";
            }
        }
    }
}
