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
    private readonly Queue<CEnvBeam> _pendingRemovals = [];
    private readonly LinkedList<TrackedVolume> _pendingVolumes = [];
    private readonly List<TrackedVolume> _trackedVolumes = [];
    private CounterStrikeSharp.API.Modules.Timers.Timer? _workTimer;
    private CounterStrikeSharp.API.Modules.Timers.Timer? _movementTimer;
    private int _failedBeams;
    private bool _enabled;
    private bool _lite;
    private bool _hideDisabled;
    private float _brightness = 3f;

    private int EdgesPerVolume => _lite ? CollisionBox.FaceEdges : CollisionBox.BoxEdges;
    private float OutlineWidth => 1f + (_brightness - 1f) * 0.25f;

    public override string ModuleName => "CS2-ShowTriggers";
    public override string ModuleVersion => "1.5.4";
    public override string ModuleAuthor => "TheIriya";
    public override string ModuleDescription => "Draws runtime bounds of triggers, clips, buttons and breakables.";

    public override void Load(bool hotReload)
    {
        AddCommand("css_showtriggers", "Enable or disable trigger outlines", OnShowTriggersCommand);
        AddCommand("css_showtriggers_type", "Enable or disable a trigger outline category", OnCategoryCommand);
        AddCommand("css_showtriggers_test", "Draw a short test beam in front of you", OnTestBeamCommand);
        AddCommand("css_showtriggers_near", "Report nearby trigger bounds", OnNearbyCommand);
        AddCommand("css_showtriggers_clip_extract", "Rebuild static Clip data from the current map VPK", OnClipExtractCommand);
        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
        RegisterListener<Listeners.OnTick>(UpdateDisabledStates);
        RegisterListener<Listeners.OnEntitySpawned>(OnEntitySpawned);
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
        ResetStaticClips();
        StopMovementTimer();
        StopWorkTimer();
        foreach (var volume in _trackedVolumes) ReleaseBeams(volume);
        _trackedVolumes.Clear();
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

        if (command.ArgCount < 2)
        {
            _enabled = !_enabled;
        }
        else
        {
            var action = command.GetArg(1).ToLowerInvariant();
            if (action == "status")
            {
                Reply(caller, command, GetStatus());
                Reply(caller, command, GetCategoryStatus());
                Reply(caller, command, StaticClipStatus(), _staticClipDrawFailure is null ? _clipStatusTone : ChatTone.Warning);
                return;
            }

            if (action == "disabled")
            {
                var mode = command.ArgCount == 3 ? command.GetArg(2).ToLowerInvariant() : "";
                if (mode is not ("gray" or "grey" or "hide"))
                {
                    Reply(caller, command, "用法：css_showtriggers disabled <gray|hide>", ChatTone.Warning);
                    return;
                }

                var hide = mode == "hide";
                if (_hideDisabled != hide)
                {
                    _hideDisabled = hide;
                    foreach (var volume in _trackedVolumes)
                    {
                        if (volume.Entity.IsValid && (volume.Disabled || IsDisabled(volume.Entity)))
                        {
                            RefreshVisibility(volume);
                        }
                    }
                    StartPendingWork();
                }
                Reply(caller, command, hide ? "禁用实体已设为隐藏。" : "禁用实体已设为灰色显示。", ChatTone.Success);
                return;
            }

            if (action == "brightness")
            {
                if (command.ArgCount != 3 ||
                    !float.TryParse(command.GetArg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out var brightness)
                    || !float.IsFinite(brightness) || brightness is < 1 or > 8)
                {
                    Reply(caller, command, "用法：css_showtriggers brightness <1-8>，默认 3。", ChatTone.Warning);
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
                if (!TryApplyAction(mode, _lite, out var lite))
                {
                    Reply(caller, command, "用法：css_showtriggers lite [on|off|toggle]", ChatTone.Warning);
                    return;
                }

                if (_lite != lite)
                {
                    _lite = lite;
                    RebuildVisuals();
                }
                Reply(caller, command, _lite
                    ? "省帧模式已开启，每个实体只画最大面的 4 条边。"
                    : "省帧模式已关闭，每个实体画完整外框的 12 条边。", ChatTone.Success);
                return;
            }

            if (action == "all")
            {
                var allAction = command.ArgCount >= 3
                    ? command.GetArg(2).ToLowerInvariant()
                    : "toggle";

                if (!TryApplyAction(allAction, _enabled, out var allEnabled))
                {
                    Reply(caller, command, "用法：css_showtriggers all [on|off|toggle]", ChatTone.Warning);
                    return;
                }

                var hasCategoryChanges = _categories.Values.Any(category =>
                    category.Enabled != (allEnabled && DefaultCategories.Contains(category.Name)));
                if (_enabled == allEnabled && !hasCategoryChanges)
                {
                    var unchangedMessage = allEnabled
                        ? $"默认类别（{DefaultCategoryNames}）已经开启。"
                        : "所有触发器已经关闭。";
                    Reply(caller, command, unchangedMessage);
                    if (allEnabled) EnsureStaticClipDisplay(caller, command);
                    return;
                }

                _enabled = allEnabled;
                SetCategories(allEnabled ? DefaultCategories : new HashSet<string>());

                var allCategoryVolumeCount = RebuildVisuals();
                var allMessage = allEnabled
                    ? $"默认类别（{DefaultCategoryNames}）显示已开启"
                    : "所有触发器显示已关闭";
                Reply(caller, command, $"{allMessage}。{GetDrawingSummary(allCategoryVolumeCount)}", ChatTone.Success);
                if (allEnabled) EnsureStaticClipDisplay(caller, command);
                return;
            }

            if (!TryApplyAction(action, _enabled, out var enabled))
            {
                Reply(caller, command, "用法：css_showtriggers [on|off|toggle|status|all|lite|disabled gray/hide|brightness 1-8]", ChatTone.Warning);
                return;
            }

            if (_enabled == enabled && (!enabled || _categories.Values.Any(category => category.Enabled)))
            {
                Reply(caller, command, $"总开关已经是{(enabled ? "开启" : "关闭")}状态。");
                if (enabled && _categories["clip"].Enabled) EnsureStaticClipDisplay(caller, command);
                return;
            }

            _enabled = enabled;
        }

        if (_enabled && !_categories.Values.Any(category => category.Enabled))
        {
            SetCategories(DefaultCategories);
        }
        var volumeCount = RebuildVisuals();
        Reply(caller, command, $"总开关已{(_enabled ? "开启" : "关闭")}。{GetDrawingSummary(volumeCount)}", ChatTone.Success);
        if (_enabled && _categories["clip"].Enabled) EnsureStaticClipDisplay(caller, command);
    }

    private void OnCategoryCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
        {
            return;
        }

        if (command.ArgCount < 3)
        {
            Reply(caller, command, $"用法：css_showtriggers_type <{string.Join('|', _categories.Keys)}> <on|off|toggle>", ChatTone.Warning);
            return;
        }

        var categoryName = command.GetArg(1).ToLowerInvariant();
        if (categoryName == "break") categoryName = "breakable";
        var action = command.GetArg(2).ToLowerInvariant();
        if (!_categories.TryGetValue(categoryName, out var category))
        {
            Reply(caller, command, $"未知类别。可用类别：{string.Join('、', _categories.Keys)}。", ChatTone.Warning);
            return;
        }

        if (!TryApplyAction(action, _enabled && category.Enabled, out var enabled))
        {
            Reply(caller, command, "类别开关只能使用 on、off 或 toggle。", ChatTone.Warning);
            return;
        }

        if (!_enabled && enabled)
        {
            SetCategories(new HashSet<string> { categoryName });
            _enabled = true;
        }
        else if (category.Enabled == enabled)
        {
            Reply(caller, command, $"{categoryName} 类别已经是{(enabled ? "开启" : "关闭")}状态。");
            if (enabled && categoryName == "clip") EnsureStaticClipDisplay(caller, command);
            return;
        }

        category.Enabled = enabled;
        var volumeCount = RebuildVisuals();
        Reply(caller, command, $"{CategoryChatColor(categoryName)}{categoryName}{ChatColors.Lime} 类别已{(enabled ? "开启" : "关闭")}。{GetDrawingSummary(volumeCount)}", ChatTone.Success);
        if (enabled && categoryName == "clip") EnsureStaticClipDisplay(caller, command);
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
            var categoryText = volume.Category.Enabled ? "" : "，类别关闭";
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
        var counts = _trackedVolumes.Where(volume => volume.Bounds.HasValue)
            .GroupBy(volume => volume.Category.Name)
            .ToDictionary(group => group.Key, group => group.Count());
        return string.Join(", ", _categories.Values.Select(category =>
            $"{(category.Enabled ? CategoryChatColor(category.Name) : ChatColors.Grey)}{category.Name}"
            + $"={(category.Enabled ? "on" : "off")}({counts.GetValueOrDefault(category.Name)})"));
    }

    private string GetStatus()
    {
        var beamCount = _trackedVolumes.Sum(volume => volume.Beams.Count(beam => beam is { IsValid: true }))
            + _staticClipBeams.Count;
        var count = _trackedVolumes.Count(volume => volume.Bounds.HasValue);
        var disabled = _trackedVolumes.Count(volume => volume.Disabled);
        return $"v{ModuleVersion} 总开关={(_enabled ? "on" : "off")}，省帧={(_lite ? "on" : "off")}，"
            + $"禁用 {disabled} 个（{(_hideDisabled ? "隐藏" : "灰色")}），亮度 {_brightness:0.##}，"
            + $"beam {beamCount} 条，待移除 {_pendingRemovals.Count}，创建失败 {_failedBeams}。"
            + GetDrawingSummary(count);
    }

    private string GetDrawingSummary(int volumeCount) =>
        $"有效外框 {volumeCount} 个，待画 {_pendingVolumes.Count} 个，范围无效 {_trackedVolumes.Count - volumeCount} 个。";

    private int RebuildVisuals(bool repairStaticClips = false)
    {
        _failedBeams = 0;

        // Keep completed outlines when only one category changes.
        var retained = new HashSet<uint>();
        for (var i = _trackedVolumes.Count - 1; i >= 0; i--)
        {
            var volume = _trackedVolumes[i];
            if (_enabled && volume.Category.Enabled && volume.Entity.IsValid
                && volume.Beams.Length == EdgesPerVolume && volume.Beams.All(beam => beam is { IsValid: true }))
            {
                RefreshVisibility(volume);
                retained.Add(volume.Entity.Index);
                continue;
            }

            ReleaseBeams(volume);
            _trackedVolumes.RemoveAt(i);
        }

        if (_enabled)
        {
            var viewers = Utilities.GetPlayers()
                .Where(player => !player.IsBot && !player.IsHLTV)
                .Select(player => player.PlayerPawn.Value?.AbsOrigin)
                .OfType<Vector>()
                .Select(ToVector3)
                .ToArray();

            var drawOrder = new List<(TrackedVolume Volume, float Distance)>();
            foreach (var (entity, category) in EnumerateTriggerEntities())
            {
                if (!category.Enabled || retained.Contains(entity.Index)) continue;

                var volume = new TrackedVolume(entity, category);
                _trackedVolumes.Add(volume);
                if (volume.Bounds is not { } box || (_hideDisabled && volume.Disabled)) continue;

                var distance = viewers.Length == 0 ? 0 : viewers.Min(box.DistanceSquared);
                drawOrder.Add((volume, distance));
            }

            foreach (var (volume, _) in drawOrder.OrderBy(entry => entry.Distance))
            {
                QueueDrawing(volume);
            }
        }

        EnsureMovementTimer();
        RefreshStaticClipVisibility(repairStaticClips);
        StartPendingWork();
        return _trackedVolumes.Count(volume => volume.Bounds.HasValue);
    }

    private void OnEntitySpawned(CEntityInstance instance)
    {
        if (!_enabled || !instance.IsValid) return;
        var name = instance.DesignerName;
        if (string.IsNullOrEmpty(name) || name == "env_beam") return;
        name = name.ToLowerInvariant();
        var category = FindCategory(name);
        if (category is not { Enabled: true } ||
            _trackedVolumes.Any(volume => volume.Entity.IsValid && volume.Entity.Index == instance.Index)) return;

        var volume = new TrackedVolume(AsVolumeEntity(instance, name), category);
        _trackedVolumes.Add(volume);
        if (volume.Bounds.HasValue && !(_hideDisabled && volume.Disabled))
        {
            QueueDrawing(volume, priority: true);
            EnsureWorkTimer();
        }
        EnsureMovementTimer();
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
        CBaseButton button => button.Disabled || button.Locked,
        CFuncVPhysicsClip clip => clip.Disabled,
        CFuncInteractionLayerClip clip => clip.Disabled,
        CFuncBrush brush => brush.Disabled != 0,
        CBreakable breakable => breakable.LifeState != (byte)LifeState_t.LIFE_ALIVE,
        _ => false
    };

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

        if (designerName.StartsWith("func_clip", StringComparison.Ordinal)) return _categories["clip"];
        return designerName switch
        {
            "func_button" or "func_rot_button" or "func_physical_button" or "momentary_rot_button"
                => _categories["button"],
            "func_breakable" => _categories["breakable"],
            "func_brush" or "func_rotating" => _categories["invisible"],
            _ => null
        };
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

    private void QueueDrawing(TrackedVolume volume, bool priority = false)
    {
        if (volume.Pending is not null)
        {
            if (!priority) return;
            _pendingVolumes.Remove(volume.Pending);
        }
        volume.Pending = priority ? _pendingVolumes.AddFirst(volume) : _pendingVolumes.AddLast(volume);
    }

    private void ReleaseBeams(TrackedVolume volume)
    {
        if (volume.Pending is not null)
        {
            _pendingVolumes.Remove(volume.Pending);
            volume.Pending = null;
        }
        foreach (var beam in volume.Beams)
        {
            if (beam is not null) _pendingRemovals.Enqueue(beam);
        }
        volume.Beams = [];
    }

    private void StartPendingWork()
    {
        if (_pendingVolumes.Count > 0 || _pendingRemovals.Count > 0 || _pendingStaticClips.Count > 0) ProcessPendingWork();
        else StopWorkTimer();
    }

    private void EnsureWorkTimer()
    {
        if (_pendingRemovals.Count == 0 && _pendingVolumes.Count == 0 && _pendingStaticClips.Count == 0)
        {
            StopWorkTimer();
            return;
        }

        _workTimer ??= AddTimer(0.05f, ProcessPendingWork, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ProcessPendingWork()
    {
        var hasRemovals = _pendingRemovals.Count > 0;
        for (var removed = 0; removed < MaxRemovalsPerUpdate && _pendingRemovals.TryDequeue(out var beam); removed++)
        {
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
            if (!volume.Entity.IsValid || volume.Bounds is not { } box) continue;
            volume.Disabled = IsDisabled(volume.Entity);
            if (volume.Disabled && _hideDisabled) continue;

            box.WriteEdges(edges);
            volume.Beams = new CEnvBeam?[edges.Length];
            for (var i = 0; i < edges.Length; i++)
            {
                volume.Beams[i] = CreateBeam(edges[i], volume.Color, OutlineWidth);
            }
        }

        if (!hasRemovals || _staticClipCapacityChecked) DrawPendingStaticClips(budget);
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
        foreach (var volume in _trackedVolumes)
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
        if (_trackedVolumes.Count == 0)
        {
            StopMovementTimer();
            return;
        }

        _movementTimer ??= AddTimer(0.1f, UpdateMovingVolumes, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void UpdateDisabledStates()
    {
        if (!_enabled) return;

        // Only poll flags on tracked entities. Movement and resizing use the slower timer.
        var changed = false;
        foreach (var volume in _trackedVolumes)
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
            if (volume.Bounds.HasValue) QueueDrawing(volume, priority: true);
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

    private void UpdateMovingVolumes()
    {
        Span<CollisionEdge> edges = stackalloc CollisionEdge[EdgesPerVolume];
        for (var index = _trackedVolumes.Count - 1; index >= 0; index--)
        {
            var volume = _trackedVolumes[index];
            if (!volume.Entity.IsValid)
            {
                ReleaseBeams(volume);
                _trackedVolumes.RemoveAt(index);
                continue;
            }

            if (volume.Disabled && _hideDisabled) continue;
            var bounds = ReadBounds(volume.Entity);
            if (bounds == volume.Bounds) continue;
            volume.Bounds = bounds;
            if (bounds is not { } box)
            {
                ReleaseBeams(volume);
                continue;
            }

            if (volume.Beams.Length == 0)
            {
                QueueDrawing(volume);
                continue;
            }

            box.WriteEdges(edges);
            for (var i = 0; i < edges.Length; i++)
            {
                if (volume.Beams[i] is not { IsValid: true } beam) continue;
                beam.Teleport(edges[i].Start, null, null);
                SetBeamEnd(beam, edges[i].End);
            }
        }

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
        public Color Color => Disabled ? DisabledColor : Category.Color;
        public CEnvBeam?[] Beams { get; set; } = [];
        public LinkedListNode<TrackedVolume>? Pending { get; set; }
    }
}
