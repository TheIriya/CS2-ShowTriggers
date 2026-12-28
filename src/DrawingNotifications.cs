using System.Diagnostics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

namespace CS2ShowTriggers;

public sealed partial class CS2ShowTriggersPlugin
{
    private readonly Dictionary<ulong, long> _drawingSubscribers = [];

    private void WatchDrawing(CCSPlayerController? caller, long startedAt)
    {
        if (caller is null || !_enabled) return;
        _drawingSubscribers[caller.SteamID] = startedAt;
        TryNotifyDrawingComplete();
    }

    private void TryNotifyDrawingComplete()
    {
        if (!_enabled || _drawingSubscribers.Count == 0 || _pendingVolumes.Count != 0 || _pendingStaticClips.Count != 0
            || _pendingRemovals.Count != 0 || (IsStaticClipRequested && _clipLoad is not null)) return;

        var drawn = 0;
        var incomplete = 0;
        var invalidBounds = 0;
        foreach (var volume in _trackedVolumes.Values)
        {
            if (!volume.Entity.IsValid || (_hideDisabled && volume.Disabled)) continue;
            if (!volume.Bounds.HasValue) invalidBounds++;
            else if (!volume.InDrawRange) continue;
            else if (volume.Beams.Length == EdgesPerVolume && volume.Beams.All(beam => beam is { IsValid: true })) drawn++;
            else incomplete++;
        }

        var clipDrawn = IsStaticClipRequested ? _staticClipBeams.Values.Count(beam => beam.IsValid) : 0;
        var summary = $"实体外框 {drawn} 个";
        if (IsStaticClipRequested) summary += $"，静态 Clip {clipDrawn}/{_visibleStaticClipEdges.Count} 条";
        if (invalidBounds != 0) summary += $"，跳过无有效范围的实体 {invalidBounds} 个";
        if (incomplete != 0) summary += $"，{incomplete} 个外框未画完整";

        var clipFailure = !IsStaticClipRequested ? null
            : _staticClipDrawFailure ?? (_staticClips is null ? _clipLoadStatus : null);
        if (clipFailure is not null) summary += $"，静态 Clip：{clipFailure}";
        var finished = incomplete == 0 && clipFailure is null && clipDrawn == _visibleStaticClipEdges.Count;
        var drewAnything = drawn + clipDrawn > 0;
        var result = !finished ? "绘制未完成" : drewAnything ? "绘制完成" : "当前绘制范围内没有可绘制的线框";
        var tone = !finished ? ChatTone.Warning : drewAnything ? ChatTone.Success : ChatTone.Info;

        foreach (var player in Utilities.GetPlayers())
        {
            if (player.IsValid && _drawingSubscribers.TryGetValue(player.SteamID, out var startedAt) && IsAdmin(player))
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                PrintColoredChat(player, $"{result}（{elapsed:0.0} 秒）。{summary}。", tone);
            }
        }
        _drawingSubscribers.Clear();
    }
}
