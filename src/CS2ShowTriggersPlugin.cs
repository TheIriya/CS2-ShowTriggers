using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using Vector3 = System.Numerics.Vector3;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;

namespace CS2ShowTriggers;

public sealed partial class CS2ShowTriggersPlugin : BasePlugin
{
    private const string AdminPermission = "@css/generic";
    private const float TestBeamWidth = 3.0f;
    private const float DefaultDrawRadius = 2000f;
    private const uint ButtonToggleSpawnFlag = 1 << 5;
    private static readonly Color DisabledColor = Color.FromArgb(255, 135, 135, 135);
    private const int MaxSegmentsPerUpdate = 24;
    private const int MaxRemovalsPerUpdate = 48;
    private static readonly HashSet<string> DefaultCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "hurt", "teleport", "push", "clip", "button", "breakable"
    };
    private static readonly string DefaultCategoryNames = string.Join('、', DefaultCategories);

    private readonly Dictionary<string, TriggerCategory> _categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["multiple"] = new("multiple", Color.FromArgb(255, 55, 220, 90)),
        ["once"] = new("once", Color.FromArgb(255, 150, 255, 70)),
        ["teleport"] = new("teleport", Color.FromArgb(255, 40, 115, 255)),
        ["clip"] = new("clip", Color.FromArgb(255, 190, 75, 255)),
        ["push"] = new("push", Color.FromArgb(255, 45, 225, 75)),
        ["hurt"] = new("hurt", Color.FromArgb(255, 255, 45, 45)),
        ["button"] = new("button", Color.FromArgb(255, 0, 235, 255)),
        ["breakable"] = new("breakable", Color.FromArgb(255, 255, 125, 15)),
        ["gravity"] = new("gravity", Color.FromArgb(255, 255, 225, 55)),
        ["invisible"] = new("invisible", Color.FromArgb(255, 235, 235, 235)),
        ["other"] = new("other", Color.FromArgb(255, 235, 235, 235))
    };

    private readonly List<CEnvBeam> _testBeams = [];
    private readonly LinkedList<CEnvBeam> _pendingRemovals = [];
    private readonly LinkedList<TrackedVolume> _pendingVolumes = [];
    private readonly Dictionary<nint, TrackedVolume> _trackedVolumes = [];
    private List<Vector3> _viewerPositions = [];
    private List<Vector3> _viewerPositionBuffer = [];
    private CounterStrikeSharp.API.Modules.Timers.Timer? _workTimer;
    private CounterStrikeSharp.API.Modules.Timers.Timer? _movementTimer;
    private int _failedBeams;
    private bool _enabled;
    private bool _lite;
    private bool _hideDisabled;
    private float _brightness = 3f;
    private float _drawRadius = DefaultDrawRadius;

    private int EdgesPerVolume => _lite ? CollisionBox.FaceEdges : CollisionBox.BoxEdges;
    private float OutlineWidth => 1f + (_brightness - 1f) * 0.25f;
    private float DrawRadiusSquared => _drawRadius * _drawRadius;
    private bool DrawWholeMap => _drawRadius == 0;
    private string DrawRangeLabel => DrawWholeMap ? "全图（0）" : $"半径 {_drawRadius:0.##}";

    public override string ModuleName => "CS2-ShowTriggers";
    public override string ModuleVersion => "1.5.5";
    public override string ModuleAuthor => "TheIriya";
    public override string ModuleDescription => "Draws runtime bounds of triggers, clips, buttons and breakables.";

    public override void Load(bool hotReload)
    {
        AddCommand("css_showtriggers", "Enable or disable trigger outlines", OnShowTriggersCommand);
        AddCommand("css_st", "Enable or disable trigger outlines", OnShowTriggersCommand);
        AddCommand("css_showtriggers_type", "Enable or disable a trigger outline category", OnCategoryCommand);
        AddCommand("css_showtriggers_test", "Draw a short test beam in front of you", OnTestBeamCommand);
        AddCommand("css_showtriggers_near", "Report nearby trigger bounds", OnNearbyCommand);
        AddCommand("css_showtriggers_clip_extract", "Rebuild static Clip data from the current map VPK", OnClipExtractCommand);
        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
        RegisterListener<Listeners.OnTick>(UpdateDisabledStates);
        RegisterListener<Listeners.OnEntitySpawned>(OnEntitySpawned);
        RegisterListener<Listeners.OnEntityDeleted>(OnEntityDeleted);
        RegisterEventHandler<EventServerSpawn>(OnClipServerSpawn);
        RegisterEventHandler<EventRoundStart>((@event, info) =>
        {
            if (_enabled) RebuildVisuals(repairStaticClips: true);
            return HookResult.Continue;
        });
        if (hotReload) StartClipExtraction(force: false);
    }

    private void OnMapStart(string mapName)
    {
        ResetMapVisuals();
        _clipMapName = mapName;
        _hideDisabled = false;
        SetCategories(DefaultCategories);
        StartClipExtraction(force: false);
    }

    private void OnMapEnd()
    {
        _clipMapName = null;
        _mountedWorkshopMap = null;
        ResetMapVisuals();
    }

    private void ResetMapVisuals()
    {
        _enabled = false;
        _drawingSubscribers.Clear();
        ResetStaticClips();
        StopMovementTimer();
        StopWorkTimer();
        foreach (var volume in _trackedVolumes.Values) ReleaseBeams(volume);
        _trackedVolumes.Clear();
        _viewerPositions.Clear();
        _viewerPositionBuffer.Clear();
        _pendingVolumes.Clear();
        _failedBeams = 0;
        foreach (var beam in _pendingRemovals.Concat(_testBeams))
        {
            if (beam.IsValid) beam.Remove();
        }
        _pendingRemovals.Clear();
        _testBeams.Clear();
    }

    public override void Unload(bool hotReload)
    {
        OnMapEnd();
    }

    private void SetCategories(IReadOnlySet<string> enabled)
    {
        _clipTypeOverrides.Clear();
        foreach (var category in _categories.Values)
        {
            category.Enabled = enabled.Contains(category.Name);
        }
    }

    private void OnShowTriggersCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
        {
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        var action = command.ArgCount >= 2 ? command.GetArg(1).ToLowerInvariant() : "toggle";
        if (action == "status")
        {
            Reply(caller, command, GetStatus());
            Reply(caller, command, GetCategoryStatus());
            Reply(caller, command, StaticClipStatus(), _staticClipDrawFailure is null ? _clipStatusTone : ChatTone.Warning);
            return;
        }

        if (action is "r" or "radius")
        {
            OnDrawRadiusCommand(caller, command, startedAt);
            return;
        }

        if (action == "disabled")
        {
            var mode = command.ArgCount == 3 ? command.GetArg(2).ToLowerInvariant() : "";
            if (mode is not ("gray" or "grey" or "hide"))
            {
                Reply(caller, command, "用法：!st disabled <gray|hide>", ChatTone.Warning);
                return;
            }

            var hide = mode == "hide";
            var drawing = false;
            if (_hideDisabled != hide)
            {
                if (caller is not null) _drawingSubscribers.Remove(caller.SteamID);
                _hideDisabled = hide;
                foreach (var volume in _trackedVolumes.Values)
                {
                    if (volume.Entity.IsValid && (volume.Disabled || IsDisabled(volume.Entity)))
                    {
                        RefreshVisibility(volume);
                    }
                }
                drawing = !hide && _enabled && _pendingVolumes.Count > 0;
                StartPendingWork();
            }
            Reply(caller, command, hide ? "禁用实体已设为隐藏。" : "禁用实体已设为灰色显示。", ChatTone.Success);
            if (drawing) WatchDrawing(caller, startedAt);
            return;
        }

        if (action == "brightness")
        {
            if (command.ArgCount != 3 ||
                !float.TryParse(command.GetArg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out var brightness)
                || !float.IsFinite(brightness) || brightness is < 1 or > 8)
            {
                Reply(caller, command, "用法：!st brightness <1-8>，默认 3。", ChatTone.Warning);
                return;
            }

            if (brightness != _brightness)
            {
                _brightness = brightness;
                UpdateBrightness();
            }
            Reply(caller, command, $"Beam 亮度倍率 {_brightness:0.##}，线宽 {OutlineWidth:0.##}。", ChatTone.Success);
            return;
        }

        if (action == "lite")
        {
            var mode = command.ArgCount >= 3 ? command.GetArg(2).ToLowerInvariant() : "toggle";
            if (command.ArgCount > 3 || !TryApplyAction(mode, _lite, out var lite))
            {
                Reply(caller, command, "用法：!st lite [on/off]", ChatTone.Warning);
                return;
            }

            var changed = _lite != lite;
            _lite = lite;
            var liteMessage = lite
                ? "省帧模式已开启，每个实体只画最大面的 4 条边。"
                : "省帧模式已关闭，每个实体画完整外框的 12 条边。";
            UpdateDisplay(caller, command, liteMessage, startedAt, rebuild: changed, notifyDrawing: changed && _enabled, reportClipLoad: false);
            return;
        }

        if (action == "all")
        {
            var allAction = command.ArgCount >= 3
                ? command.GetArg(2).ToLowerInvariant()
                : "toggle";

            if (command.ArgCount > 3 || !TryApplyAction(allAction, _enabled, out var allEnabled))
            {
                Reply(caller, command, "用法：!st all [on/off]", ChatTone.Warning);
                return;
            }

            var hasCategoryChanges = _clipTypeOverrides.Count != 0 || _categories.Values.Any(category =>
                category.Enabled != (allEnabled && DefaultCategories.Contains(category.Name)));
            if (_enabled == allEnabled && !hasCategoryChanges)
            {
                var unchangedMessage = allEnabled
                    ? $"默认类别（{DefaultCategoryNames}）已经开启。"
                    : "所有触发器已经关闭。";
                UpdateDisplay(caller, command, unchangedMessage, startedAt, rebuild: false, notifyDrawing: allEnabled, reportClipLoad: true);
                return;
            }

            _enabled = allEnabled;
            SetCategories(allEnabled ? DefaultCategories : new HashSet<string>());

            var allMessage = allEnabled
                ? $"默认类别（{DefaultCategoryNames}）显示已开启。"
                : "所有触发器显示已关闭。";
            UpdateDisplay(caller, command, allMessage, startedAt, rebuild: true, notifyDrawing: allEnabled, reportClipLoad: true);
            return;
        }

        var categoryName = NormalizeCategoryName(action);
        if (IsCategoryName(categoryName))
        {
            ApplyCategoryCommand(caller, command, categoryName, startedAt);
            return;
        }

        if (command.ArgCount > 2 || !TryApplyAction(action, _enabled, out var enabled))
        {
            ReplyCategoryUsage(caller, command);
            return;
        }

        var rebuild = _enabled != enabled || (enabled && !HasSelectedCategories);
        _enabled = enabled;
        if (enabled && !HasSelectedCategories) SetCategories(DefaultCategories);
        var state = enabled ? "开启" : "关闭";
        var message = rebuild ? $"总开关已{state}。" : $"总开关已经{state}。";
        UpdateDisplay(caller, command, message, startedAt, rebuild, notifyDrawing: enabled, reportClipLoad: true);
    }

    private void OnCategoryCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command)) return;
        var category = NormalizeCategoryName(command.ArgCount >= 2 ? command.GetArg(1).ToLowerInvariant() : "");
        if (IsCategoryName(category)) ApplyCategoryCommand(caller, command, category, Stopwatch.GetTimestamp());
        else ReplyCategoryUsage(caller, command);
    }

    private static string NormalizeCategoryName(string name)
    {
        if (name.StartsWith("trigger_", StringComparison.Ordinal)) name = name[8..];
        return name == "break" ? "breakable" : name;
    }

    private bool IsCategoryName(string name) => _categories.ContainsKey(name) || IsClipTypeName(name)
        || (_staticClips?.Types.Contains(name, StringComparer.OrdinalIgnoreCase) ?? false);

    private void ReplyCategoryUsage(CCSPlayerController? caller, CommandInfo command)
    {
        Reply(caller, command, "用法：!st <all 或类别> [on/off]，省略 on/off 时切换。", ChatTone.Warning);
        Reply(caller, command, $"类别：{string.Join('、', _categories.Keys)}、playerclip、npcclip、csgo_grenadeclip、navclip 等。查询：!st status。半径：!st r [数值]", ChatTone.Info);
    }

    private bool HasSelectedCategories => _categories.Values.Any(category => category.Enabled) || _clipTypeOverrides.Count != 0;

    private void ApplyCategoryCommand(CCSPlayerController? caller, CommandInfo command, string name, long startedAt)
    {
        var category = _categories.GetValueOrDefault(name);
        var selected = category?.Enabled ?? IsStaticClipTypeEnabled(name);
        var action = command.ArgCount >= 3 ? command.GetArg(2).ToLowerInvariant() : "toggle";
        if (command.ArgCount > 3 || !TryApplyAction(action, _enabled && selected, out var enabled))
        {
            Reply(caller, command, $"用法：!st {name} [on/off]", ChatTone.Warning);
            return;
        }

        var isClipCommand = category is null || name == "clip";
        var changed = selected != enabled || (!_enabled && enabled) || (name == "clip" && _clipTypeOverrides.Count != 0);
        if (!_enabled && enabled)
        {
            SetCategories(new HashSet<string>());
            _enabled = true;
        }

        if (changed)
        {
            if (category is null)
            {
                if (enabled == _categories["clip"].Enabled) _clipTypeOverrides.Remove(name);
                else _clipTypeOverrides.Add(name);
            }
            else
            {
                category.Enabled = enabled;
                if (name == "clip") _clipTypeOverrides.Clear();
            }
        }

        var state = enabled ? "开启" : "关闭";
        var message = $"{CategoryChatColor(isClipCommand ? "clip" : name)}{name}{ChatColors.Lime} {(changed ? "已" : "已经")}{state}。";
        UpdateDisplay(caller, command, message, startedAt, changed, notifyDrawing: enabled, reportClipLoad: isClipCommand);
    }

    private void UpdateDisplay(CCSPlayerController? caller, CommandInfo command, string message, long startedAt,
        bool rebuild, bool notifyDrawing, bool reportClipLoad)
    {
        if (!_enabled) _drawingSubscribers.Clear();
        else if (rebuild && caller is not null) _drawingSubscribers.Remove(caller.SteamID);
        if (notifyDrawing && reportClipLoad && IsStaticClipRequested && _staticClips is null && _clipLoad is null)
            StartClipExtraction(force: false);

        if (rebuild) RebuildVisuals();
        Reply(caller, command, message, rebuild ? ChatTone.Success : ChatTone.Info);
        if (notifyDrawing && reportClipLoad && IsStaticClipRequested && _clipLoad is not null)
            ReplyClipLoad(caller, command);
        if (notifyDrawing) WatchDrawing(caller, startedAt);
    }

    private void OnDrawRadiusCommand(CCSPlayerController? caller, CommandInfo command, long startedAt)
    {
        if (command.ArgCount == 2)
        {
            Reply(caller, command, $"当前绘制范围：{DrawRangeLabel}。默认半径 {DefaultDrawRadius:0}，0 为全图。");
            return;
        }

        if (command.ArgCount != 3
            || !float.TryParse(command.GetArg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            || radius < 0 || !float.IsFinite(radius * radius))
        {
            Reply(caller, command, $"用法：!st r <半径>，默认 {DefaultDrawRadius:0}，0 为全图。", ChatTone.Warning);
            return;
        }

        var changed = radius != _drawRadius;
        _drawRadius = radius;
        Reply(caller, command, $"绘制范围已设为{DrawRangeLabel}。", ChatTone.Success);
        if (!changed || !_enabled) return;

        if (caller is not null) _drawingSubscribers.Remove(caller.SteamID);
        UpdateMovingVolumes(radiusChanged: true);
        StartPendingWork();
        WatchDrawing(caller, startedAt);
    }

    private void OnTestBeamCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
        {
            return;
        }

        var pawn = caller?.PlayerPawn.Value;
        if (pawn is null || !pawn.IsValid || pawn.AbsOrigin is null)
        {
            Reply(caller, command, "需要在游戏中执行测试命令。", ChatTone.Warning);
            return;
        }

        var origin = pawn.AbsOrigin;
        var pitch = pawn.EyeAngles.X * MathF.PI / 180.0f;
        var yaw = pawn.EyeAngles.Y * MathF.PI / 180.0f;
        var forwardX = MathF.Cos(pitch) * MathF.Cos(yaw);
        var forwardY = MathF.Cos(pitch) * MathF.Sin(yaw);
        var forwardZ = -MathF.Sin(pitch);
        var start = new Vector3(
            origin.X + forwardX * 64.0f,
            origin.Y + forwardY * 64.0f,
            origin.Z + 48.0f + forwardZ * 64.0f);
        var end = new Vector3(
            start.X + forwardX * 256.0f,
            start.Y + forwardY * 256.0f,
            start.Z + forwardZ * 256.0f);

        var beam = CreateBeam(new CollisionEdge(start, end), Color.Magenta, TestBeamWidth);
        if (beam is null)
        {
            Reply(caller, command, "测试 beam 实体创建失败。", ChatTone.Error);
            return;
        }

        _testBeams.Add(beam);
        AddTimer(10.0f, () =>
        {
            if (beam.IsValid)
            {
                beam.Remove();
            }

            _testBeams.Remove(beam);
        }, TimerFlags.STOP_ON_MAPCHANGE);
        Reply(caller, command, "已在你面前创建 10 秒洋红色测试 beam。", ChatTone.Success);
    }

    private void OnNearbyCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command)) return;

        var pawnOrigin = caller?.PlayerPawn.Value?.AbsOrigin;
        if (pawnOrigin is null)
        {
            Reply(caller, command, "需要在游戏中执行此诊断命令。", ChatTone.Warning);
            return;
        }

        var radius = 800.0f;
        if (command.ArgCount >= 2 &&
            (!float.TryParse(command.GetArg(1), CultureInfo.InvariantCulture, out radius)
             || !float.IsFinite(radius) || radius <= 0))
        {
            Reply(caller, command, "用法：css_showtriggers_near [半径]。", ChatTone.Warning);
            return;
        }

        var position = ToVector3(pawnOrigin);
        var nearbyVolumes = new List<(CBaseEntity Entity, TriggerCategory Category, CollisionBox? Bounds, float Distance)>();
        foreach (var (entity, category) in EnumerateTriggerEntities())
        {
            var bounds = ReadBounds(entity);
            float distance;
            if (bounds is { } box)
                distance = MathF.Sqrt(box.DistanceSquared(position));
            else if (entity.AbsOrigin is { Handle: not 0 } origin)
                distance = Vector3.Distance(ToVector3(origin), position);
            else
                continue;

            if (distance <= radius) nearbyVolumes.Add((entity, category, bounds, distance));
        }

        if (nearbyVolumes.Count == 0)
        {
            Reply(caller, command, $"半径 {radius:0} 范围内没有找到触发器。");
            return;
        }

        Reply(caller, command, $"半径 {radius:0} 范围内找到 {nearbyVolumes.Count} 个触发器，当前显示 {(_enabled ? "开启" : "关闭")}。");
        foreach (var volume in nearbyVolumes
                     .OrderBy(result => result.Distance)
                     .Take(10))
        {
            var boundsText = "碰撞范围无效，距离按原点计算";
            if (volume.Bounds is { } box)
            {
                var size = box.Maxs - box.Mins;
                boundsText = $"外框 {size.X:0.#}×{size.Y:0.#}×{size.Z:0.#}，{EdgesPerVolume} 条边";
            }
            var categoryText = IsVolumeCategoryEnabled(volume.Entity, volume.Category) ? "" : "，类别关闭";
            var state = IsDisabled(volume.Entity) ? (_hideDisabled ? "，已禁用（隐藏）" : "，已禁用（灰色）") : "";

            Reply(caller, command,
                $"{CategoryChatColor(volume.Category.Name)}{volume.Entity.DesignerName} [{volume.Category.Name}]"
                + $"{ChatColors.LightBlue} #{volume.Entity.Index} "
                + $"距离={volume.Distance:0}，{boundsText}{state}{categoryText}。");
        }

        if (nearbyVolumes.Count > 10) Reply(caller, command, $"另有 {nearbyVolumes.Count - 10} 个未列出。");
    }

    private static bool TryApplyAction(string action, bool current, out bool enabled)
    {
        switch (action)
        {
            case "on":
                enabled = true;
                return true;
            case "off":
                enabled = false;
                return true;
            case "toggle":
                enabled = !current;
                return true;
            default:
                enabled = current;
                return false;
        }
    }

    private static bool HasAdminAccess(CCSPlayerController? caller, CommandInfo command)
    {
        if (IsAdmin(caller)) return true;

        Reply(caller, command, "仅限游戏内持有 @css/generic 权限的管理员执行此命令。", ChatTone.Error);
        return false;
    }

    private static bool IsAdmin(CCSPlayerController? caller) =>
        caller is { IsValid: true, IsBot: false, IsHLTV: false }
        && AdminManager.PlayerHasPermissions(caller, AdminPermission);

    private static void Reply(CCSPlayerController? caller, CommandInfo command, string message, ChatTone tone = ChatTone.Info)
    {
        if (caller is not { IsValid: true })
        {
            command.ReplyToCommand(message);
            return;
        }

        PrintColoredChat(caller, message, tone);
    }

    private static void PrintColoredChat(CCSPlayerController player, string message, ChatTone tone)
    {
        var color = tone switch
        {
            ChatTone.Success => ChatColors.Lime,
            ChatTone.Warning => ChatColors.Gold,
            ChatTone.Error => ChatColors.LightRed,
            _ => ChatColors.LightBlue
        };
        player.PrintToChat($" {ChatColors.Green}[ShowTriggers] {color}{message}");
    }

    private static char CategoryChatColor(string category) => category switch
    {
        "hurt" => ChatColors.Red,
        "push" or "multiple" => ChatColors.Green,
        "once" => ChatColors.Lime,
        "teleport" => ChatColors.DarkBlue,
        "clip" => ChatColors.LightPurple,
        "button" => ChatColors.LightBlue,
        "breakable" => ChatColors.Orange,
        "gravity" => ChatColors.Yellow,
        _ => ChatColors.Silver
    };

    private enum ChatTone { Info, Success, Warning, Error }

    private string GetCategoryStatus()
    {
        var counts = _trackedVolumes.Values.Where(volume => volume.Bounds.HasValue)
            .GroupBy(volume => volume.Category.Name)
            .ToDictionary(group => group.Key, group => group.Count());
        return string.Join(", ", _categories.Values.Select(category =>
        {
            var filtered = category.Name == "clip" && _clipTypeOverrides.Count != 0;
            var state = filtered ? "筛选" : category.Enabled ? "on" : "off";
            var color = filtered || category.Enabled ? CategoryChatColor(category.Name) : ChatColors.Grey;
            return $"{color}{category.Name}={state}({counts.GetValueOrDefault(category.Name)})";
        }));
    }

    private string GetStatus()
    {
        var beamCount = _trackedVolumes.Values.Sum(volume => volume.Beams.Count(beam => beam is { IsValid: true }))
            + _staticClipBeams.Count;
        var count = _trackedVolumes.Values.Count(volume => volume.Bounds.HasValue);
        var disabled = _trackedVolumes.Values.Count(volume => volume.Disabled);
        return $"v{ModuleVersion} 总开关={(_enabled ? "on" : "off")}，省帧={(_lite ? "on" : "off")}，{DrawRangeLabel}，"
            + $"禁用 {disabled} 个（{(_hideDisabled ? "隐藏" : "灰色")}），亮度 {_brightness:0.##}，"
            + $"beam {beamCount} 条，待移除 {_pendingRemovals.Count}，创建失败 {_failedBeams}。"
            + GetDrawingSummary(count);
    }

    private string GetDrawingSummary(int volumeCount) =>
        $"有效外框 {volumeCount} 个，选中 {_trackedVolumes.Values.Count(volume => volume.InDrawRange)} 个，"
        + $"待画 {_pendingVolumes.Count} 个，范围无效 {_trackedVolumes.Count - volumeCount} 个。";

    private void RebuildVisuals(bool repairStaticClips = false)
    {
        _failedBeams = 0;
        RefreshViewerPositions();

        // Keep completed outlines when only one category changes.
        foreach (var (handle, volume) in _trackedVolumes)
        {
            if (_enabled && volume.Entity.IsValid && IsVolumeCategoryEnabled(volume.Entity, volume.Category)
                && volume.Beams.Length == EdgesPerVolume && volume.Beams.All(beam => beam is { IsValid: true }))
            {
                if (UpdateVolumeRange(volume)) RefreshVisibility(volume);
                continue;
            }

            ReleaseBeams(volume);
            _trackedVolumes.Remove(handle);
        }

        if (_enabled)
        {
            var drawOrder = new List<(TrackedVolume Volume, float Distance)>();
            foreach (var (entity, category) in EnumerateTriggerEntities())
            {
                if (!IsVolumeCategoryEnabled(entity, category) || _trackedVolumes.ContainsKey(entity.Handle)) continue;

                var volume = new TrackedVolume(entity, category);
                _trackedVolumes.Add(entity.Handle, volume);
                if (volume.Bounds is not { } box) continue;

                var distance = NearestViewerDistanceSquared(box);
                volume.InDrawRange = DrawWholeMap || distance <= DrawRadiusSquared;
                if (volume.InDrawRange && !(_hideDisabled && volume.Disabled)) drawOrder.Add((volume, distance));
            }

            foreach (var (volume, _) in drawOrder.OrderBy(entry => entry.Distance))
            {
                QueueDrawing(volume);
            }
        }

        EnsureMovementTimer();
        RefreshStaticClipVisibility(refreshTypes: true, repair: repairStaticClips);
        StartPendingWork();
    }

    private void OnEntitySpawned(CEntityInstance instance)
    {
        if (!_enabled || !instance.IsValid || _trackedVolumes.ContainsKey(instance.Handle)) return;
        var name = instance.DesignerName;
        if (string.IsNullOrEmpty(name) || name == "env_beam") return;
        name = name.ToLowerInvariant();
        var category = FindCategory(name);
        if (category is null) return;

        var entity = AsVolumeEntity(instance, name);
        if (!IsVolumeCategoryEnabled(entity, category)) return;
        var volume = new TrackedVolume(entity, category);
        _trackedVolumes.Add(entity.Handle, volume);
        if (UpdateVolumeRange(volume) && !(_hideDisabled && volume.Disabled))
        {
            QueueDrawing(volume, priority: true);
            EnsureWorkTimer();
        }
        EnsureMovementTimer();
    }

    private void OnEntityDeleted(CEntityInstance instance)
    {
        if (!_trackedVolumes.Remove(instance.Handle, out var volume)) return;

        // The engine is still deleting the entity. Remove associated beams on the work timer.
        ReleaseBeams(volume, prioritizeRemoval: true);
        EnsureMovementTimer();
        EnsureWorkTimer();
    }

    private IEnumerable<(CBaseEntity Entity, TriggerCategory Category)> EnumerateTriggerEntities()
    {
        foreach (var entity in Utilities.GetAllEntities())
        {
            if (!entity.IsValid) continue;
            var name = entity.DesignerName;
            if (string.IsNullOrEmpty(name)) continue;

            name = name.ToLowerInvariant();
            var category = FindCategory(name);
            if (category is not null) yield return (AsVolumeEntity(entity, name), category);
        }
    }

    // As<T> wraps a native pointer without checking its class. Only use known schema layouts.
    private static CBaseEntity AsVolumeEntity(CEntityInstance entity, string name) => name switch
    {
        "trigger_hurt" or "trigger_push" or "trigger_teleport" or "trigger_gravity" or
        "trigger_multiple" or "trigger_once" or "trigger_remove" or "trigger_look" or
        "trigger_proximity" or "trigger_bomb_reset" or "trigger_hostage_reset" or
        "trigger_soundscape" or "trigger_snd_sos_opvar" or "trigger_tonemap" or
        "trigger_impact" or "trigger_serverragdoll" or "trigger_changelevel" or "trigger_autosave"
            => entity.As<CBaseTrigger>(),
        "func_button" or "func_rot_button" or "func_physical_button" or "momentary_rot_button"
            => entity.As<CBaseButton>(),
        "func_clip_vphysics" => entity.As<CFuncVPhysicsClip>(),
        "func_clip_interaction_layer" => entity.As<CFuncInteractionLayerClip>(),
        "func_brush" => entity.As<CFuncBrush>(),
        "func_breakable" => entity.As<CBreakable>(),
        _ => entity.As<CBaseEntity>()
    };

    private static bool IsDisabled(CBaseEntity entity) => entity switch
    {
        CBaseTrigger trigger => trigger.Disabled,
        CBaseButton button => button.Disabled || button.Locked || IsSpentButton(button),
        CFuncVPhysicsClip clip => clip.Disabled,
        CFuncInteractionLayerClip clip => clip.Disabled,
        CFuncBrush brush => brush.Disabled != 0,
        CBreakable breakable => breakable.LifeState != (byte)LifeState_t.LIFE_ALIVE,
        _ => false
    };

    private static bool IsSpentButton(CBaseButton button) =>
        (button.Wait == -1f || button.StayPushed)
        && (button.Spawnflags & ButtonToggleSpawnFlag) == 0
        && button.DesignerName != "momentary_rot_button"
        && button.Toggle_state is TOGGLE_STATE.TS_GOING_UP or TOGGLE_STATE.TS_AT_TOP;

    private TriggerCategory? FindCategory(string designerName)
    {
        if (designerName.StartsWith("trigger_", StringComparison.Ordinal))
        {
            if (designerName.Contains("teleport", StringComparison.Ordinal)) return _categories["teleport"];
            if (designerName.Contains("clip", StringComparison.Ordinal)) return _categories["clip"];
            if (designerName.Contains("push", StringComparison.Ordinal)) return _categories["push"];
            if (designerName.Contains("hurt", StringComparison.Ordinal)) return _categories["hurt"];
            if (designerName.Contains("gravity", StringComparison.Ordinal)) return _categories["gravity"];
            if (designerName == "trigger_multiple") return _categories["multiple"];
            if (designerName == "trigger_once") return _categories["once"];
            return _categories["other"];
        }

        if (designerName.StartsWith("func_clip", StringComparison.Ordinal) ||
            (designerName.StartsWith("func_", StringComparison.Ordinal) && IsClipTypeName(designerName[5..])))
            return _categories["clip"];
        return designerName switch
        {
            "func_button" or "func_rot_button" or "func_physical_button" or "momentary_rot_button"
                => _categories["button"],
            "func_breakable" => _categories["breakable"],
            "func_brush" or "func_rotating" => _categories["invisible"],
            _ => null
        };
    }

    private bool IsVolumeCategoryEnabled(CBaseEntity entity, TriggerCategory category)
    {
        if (category.Name != "clip" || _clipTypeOverrides.Count == 0) return category.Enabled;
        var name = NormalizeCategoryName(entity.DesignerName.ToLowerInvariant());
        if (name.StartsWith("func_", StringComparison.Ordinal)) name = name[5..];
        if (name.StartsWith("clip_", StringComparison.Ordinal)) name = name[5..];
        return IsStaticClipTypeEnabled(name);
    }

    private static CollisionBox? ReadBounds(CBaseEntity entity)
    {
        if (!entity.IsValid) return null;
        var collision = entity.Collision;
        var body = entity.CBodyComponent;
        if (collision is null || collision.Handle == IntPtr.Zero || body is null || body.Handle == IntPtr.Zero)
        {
            return null;
        }

        var node = body.SceneNode;
        if (node is null || node.Handle == IntPtr.Zero) return null;

        var origin = node.AbsOrigin;
        var mins = collision.Mins;
        var maxs = collision.Maxs;
        if (origin.Handle == IntPtr.Zero || mins.Handle == IntPtr.Zero || maxs.Handle == IntPtr.Zero)
        {
            return null;
        }

        var angles = Vector3.Zero;
        if (collision.SolidType != SolidType_t.SOLID_BBOX)
        {
            var rotation = node.AbsRotation;
            if (rotation.Handle == IntPtr.Zero) return null;
            angles = new Vector3(rotation.X, rotation.Y, rotation.Z);
        }

        return CollisionBox.TryCreate(ToVector3(origin), angles, ToVector3(mins), ToVector3(maxs), out var box)
            ? box : null;
    }

    private static Vector3 ToVector3(Vector vector) => new(vector.X, vector.Y, vector.Z);

    private bool RefreshViewerPositions()
    {
        _viewerPositionBuffer.Clear();
        if (!_enabled)
        {
            var hadViewers = _viewerPositions.Count != 0;
            _viewerPositions.Clear();
            return hadViewers;
        }

        foreach (var player in Utilities.GetPlayers())
        {
            if (!player.IsValid || player.IsHLTV || player.PlayerPawn.Value is not { IsValid: true } pawn
                || pawn.AbsOrigin is not { Handle: not 0 } origin) continue;

            var position = ToVector3(origin);
            if (float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z))
                _viewerPositionBuffer.Add(position);
        }

        if (_viewerPositions.SequenceEqual(_viewerPositionBuffer)) return false;
        (_viewerPositions, _viewerPositionBuffer) = (_viewerPositionBuffer, _viewerPositions);
        return true;
    }

    private float NearestViewerDistanceSquared(CollisionBox box)
    {
        var closest = float.PositiveInfinity;
        foreach (var position in _viewerPositions)
        {
            closest = MathF.Min(closest, box.DistanceSquared(position));
            if (closest == 0) break;
        }
        return closest;
    }

    private bool UpdateVolumeRange(TrackedVolume volume)
    {
        volume.InDrawRange = volume.Bounds is { } box && (DrawWholeMap || NearestViewerDistanceSquared(box) <= DrawRadiusSquared);
        if (!volume.InDrawRange && (volume.Pending is not null || volume.Beams.Length != 0)) ReleaseBeams(volume);
        return volume.InDrawRange;
    }

    private void QueueDrawing(TrackedVolume volume, bool priority = false)
    {
        if (volume.Pending is not null)
        {
            if (!priority) return;
            _pendingVolumes.Remove(volume.Pending);
        }
        volume.Pending = priority ? _pendingVolumes.AddFirst(volume) : _pendingVolumes.AddLast(volume);
    }

    private void ReleaseBeams(TrackedVolume volume, bool prioritizeRemoval = false)
    {
        if (volume.Pending is not null)
        {
            _pendingVolumes.Remove(volume.Pending);
            volume.Pending = null;
        }
        foreach (var beam in volume.Beams)
        {
            if (beam is null) continue;
            if (prioritizeRemoval) _pendingRemovals.AddFirst(beam);
            else _pendingRemovals.AddLast(beam);
        }
        volume.Beams = [];
    }

    private void StartPendingWork()
    {
        if (_pendingVolumes.Count > 0 || _pendingRemovals.Count > 0 || _pendingStaticClips.Count > 0) ProcessPendingWork();
        else EnsureWorkTimer();
    }

    private void EnsureWorkTimer()
    {
        if (_pendingRemovals.Count == 0 && _pendingVolumes.Count == 0 && _pendingStaticClips.Count == 0)
        {
            StopWorkTimer();
            TryNotifyDrawingComplete();
            return;
        }

        _workTimer ??= AddTimer(0.05f, ProcessPendingWork, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ProcessPendingWork()
    {
        for (var removed = 0; removed < MaxRemovalsPerUpdate && _pendingRemovals.First is { } firstRemoval; removed++)
        {
            var beam = firstRemoval.Value;
            _pendingRemovals.RemoveFirst();
            if (beam.IsValid) beam.Remove();
        }

        Span<CollisionEdge> edges = stackalloc CollisionEdge[EdgesPerVolume];
        var budget = MaxSegmentsPerUpdate;
        for (; budget >= edges.Length && _pendingVolumes.First is { } first;
             budget -= edges.Length)
        {
            var volume = first.Value;
            _pendingVolumes.RemoveFirst();
            volume.Pending = null;
            if (!volume.InDrawRange || !volume.Entity.IsValid || volume.Bounds is not { } box) continue;
            volume.Disabled = IsDisabled(volume.Entity);
            if (volume.Disabled && _hideDisabled) continue;

            box.WriteEdges(edges);
            volume.Beams = new CEnvBeam?[edges.Length];
            for (var i = 0; i < edges.Length; i++)
            {
                volume.Beams[i] = CreateBeam(edges[i], volume.Color, OutlineWidth);
            }
        }

        DrawPendingStaticClips(budget);
        EnsureWorkTimer();
    }

    private CEnvBeam? CreateBeam(CollisionEdge edge, Color color, float width)
    {
        var beam = Utilities.CreateEntityByName<CEnvBeam>("env_beam");
        if (beam is null || !beam.IsValid)
        {
            _failedBeams++;
            return null;
        }

        beam.BoltWidth = width;
        beam.Width = width;
        beam.EndWidth = width;
        beam.HDRColorScale = _brightness;
        beam.Render = color;
        beam.Teleport(edge.Start, Vector3.Zero, Vector3.Zero);
        beam.DispatchSpawn();
        SetBeamEnd(beam, edge.End);
        return beam;
    }

    private void UpdateBrightness()
    {
        var hdrNetworked = Schema.IsSchemaFieldNetworked("CBeam", "m_flHDRColorScale");
        foreach (var volume in _trackedVolumes.Values)
        {
            foreach (var beam in volume.Beams)
            {
                ApplyOutlineBrightness(beam);
            }
        }
        foreach (var beam in _staticClipBeams.Values) ApplyOutlineBrightness(beam);
        foreach (var beam in _testBeams)
        {
            if (beam.IsValid) ApplyBrightness(beam);
        }

        void ApplyOutlineBrightness(CEnvBeam? beam)
        {
            if (beam is not { IsValid: true }) return;
            beam.BoltWidth = beam.Width = beam.EndWidth = OutlineWidth;
            Utilities.SetStateChanged(beam, "CBeam", "m_fWidth");
            Utilities.SetStateChanged(beam, "CBeam", "m_fEndWidth");
            ApplyBrightness(beam);
        }

        void ApplyBrightness(CEnvBeam beam)
        {
            beam.HDRColorScale = _brightness;
            if (hdrNetworked) Utilities.SetStateChanged(beam, "CBeam", "m_flHDRColorScale");
        }
    }

    private void StopWorkTimer()
    {
        _workTimer?.Kill();
        _workTimer = null;
    }

    private void EnsureMovementTimer()
    {
        if (_trackedVolumes.Count == 0 && !(IsStaticClipRequested && _staticClips is not null))
        {
            StopMovementTimer();
            return;
        }

        _movementTimer ??= AddTimer(0.1f, () => UpdateMovingVolumes(), TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void UpdateDisabledStates()
    {
        if (!_enabled) return;

        // Only poll flags on tracked entities. Movement and resizing use the slower timer.
        var changed = false;
        foreach (var volume in _trackedVolumes.Values)
        {
            if (!volume.Entity.IsValid || IsDisabled(volume.Entity) == volume.Disabled) continue;
            RefreshVisibility(volume);
            changed = true;
        }

        if (changed) StartPendingWork();
    }

    private void RefreshVisibility(TrackedVolume volume)
    {
        var wasDisabled = volume.Disabled;
        volume.Disabled = IsDisabled(volume.Entity);
        if (volume.Disabled && _hideDisabled)
        {
            ReleaseBeams(volume);
            return;
        }

        if (volume.Beams.Length == 0)
        {
            volume.Bounds = ReadBounds(volume.Entity);
            if (UpdateVolumeRange(volume)) QueueDrawing(volume, priority: true);
            return;
        }

        if (volume.Disabled == wasDisabled) return;
        foreach (var beam in volume.Beams)
        {
            if (beam is not { IsValid: true }) continue;
            beam.Render = volume.Color;
            Utilities.SetStateChanged(beam, "CBaseModelEntity", "m_clrRender");
        }
    }

    private void UpdateMovingVolumes(bool radiusChanged = false, bool staticClipsLoaded = false)
    {
        var viewersMoved = RefreshViewerPositions();
        Span<CollisionEdge> edges = stackalloc CollisionEdge[EdgesPerVolume];
        foreach (var (handle, volume) in _trackedVolumes)
        {
            if (!volume.Entity.IsValid)
            {
                ReleaseBeams(volume);
                _trackedVolumes.Remove(handle);
                continue;
            }

            var previousBounds = volume.Bounds;
            volume.Bounds = ReadBounds(volume.Entity);
            if (viewersMoved || radiusChanged || volume.Bounds != previousBounds) UpdateVolumeRange(volume);
            if (!volume.InDrawRange || (volume.Disabled && _hideDisabled) || volume.Bounds is not { } box) continue;

            if (volume.Beams.Length == 0)
            {
                QueueDrawing(volume);
                continue;
            }

            if (box == previousBounds) continue;

            box.WriteEdges(edges);
            for (var i = 0; i < edges.Length; i++)
            {
                if (volume.Beams[i] is not { IsValid: true } beam) continue;
                beam.Teleport(edges[i].Start, null, null);
                SetBeamEnd(beam, edges[i].End);
            }
        }

        if (staticClipsLoaded) RefreshStaticClipVisibility(refreshTypes: true);
        else UpdateStaticClipRange(radiusChanged);
        EnsureMovementTimer();
        EnsureWorkTimer();
    }

    private static void SetBeamEnd(CEnvBeam beam, Vector3 end)
    {
        var endPosition = beam.EndPos;
        endPosition.X = end.X;
        endPosition.Y = end.Y;
        endPosition.Z = end.Z;
        Utilities.SetStateChanged(beam, "CBeam", "m_vecEndPos");
    }

    private void StopMovementTimer()
    {
        _movementTimer?.Kill();
        _movementTimer = null;
    }

    private sealed class TriggerCategory(string name, Color color)
    {
        public string Name { get; } = name;
        public Color Color { get; } = color;
        public bool Enabled { get; set; } = DefaultCategories.Contains(name);
    }

    private sealed class TrackedVolume(CBaseEntity entity, TriggerCategory category)
    {
        public CBaseEntity Entity { get; } = entity;
        public TriggerCategory Category { get; } = category;
        public CollisionBox? Bounds { get; set; } = ReadBounds(entity);
        public bool Disabled { get; set; } = IsDisabled(entity);
        public bool InDrawRange { get; set; }
        public Color Color => Disabled ? DisabledColor : Category.Color;
        public CEnvBeam?[] Beams { get; set; } = [];
        public LinkedListNode<TrackedVolume>? Pending { get; set; }
    }
}
