using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Research helper: logs what drives AgentHousingCatalogPreview, so we can see how a preview is opened
/// and how the vanilla move/rotate controls talk to it (UI events into ReceiveEvent, Show/Hide, ...).
/// Every entry also records the agent state right after the call: item, row id, transform, model pointer.
/// </summary>
public sealed unsafe class AgentEventLogger : IDisposable
{
    // AgentInterface / AtkEventInterface virtual function indices (from ClientStructs).
    private const int VfReceiveEvent = 0;
    private const int VfShow = 3;
    private const int VfShowFromLua = 4;
    private const int VfHide = 5;
    private const int VfOnGameEvent = 10;

    private const int MaxLog = 200;

    private delegate AtkValue* ReceiveEventDelegate(AgentInterface* agent, AtkValue* returnValue, AtkValue* values, uint valueCount, ulong eventKind);
    private delegate void AgentVoidDelegate(AgentInterface* agent);
    private delegate void ShowFromLuaDelegate(AgentInterface* agent, int id, int* args, long argCount);
    private delegate void OnGameEventDelegate(AgentInterface* agent, int gameEvent);

    private readonly List<string> log = [];

    private Hook<ReceiveEventDelegate>? receiveEventHook;
    private Hook<AgentVoidDelegate>? showHook;
    private Hook<ShowFromLuaDelegate>? showFromLuaHook;
    private Hook<AgentVoidDelegate>? hideHook;
    private Hook<OnGameEventDelegate>? onGameEventHook;

    public AgentEventLogger()
    {
        Plugin.Framework.RunOnFrameworkThread(Install);
    }

    public bool Enabled { get; set; }

    public bool IsInstalled => receiveEventHook != null;

    public IReadOnlyList<string> Log => log;

    public void Clear() => log.Clear();

    public void Dispose()
    {
        receiveEventHook?.Dispose();
        showHook?.Dispose();
        showFromLuaHook?.Dispose();
        hideHook?.Dispose();
        onGameEventHook?.Dispose();
    }

    private void Install()
    {
        var agent = AgentHousingCatalogPreview.Instance();
        if (agent == null)
        {
            Plugin.Log.Warning("PreviewLimit: AgentHousingCatalogPreview not available; agent events not logged.");
            return;
        }

        // The vtable is specific to this agent class, so these hooks only see this agent.
        var vtable = *(nint**)agent;
        try
        {
            receiveEventHook = Plugin.GameInterop.HookFromAddress<ReceiveEventDelegate>(vtable[VfReceiveEvent], ReceiveEventDetour);
            showHook = Plugin.GameInterop.HookFromAddress<AgentVoidDelegate>(vtable[VfShow], ShowDetour);
            showFromLuaHook = Plugin.GameInterop.HookFromAddress<ShowFromLuaDelegate>(vtable[VfShowFromLua], ShowFromLuaDetour);
            hideHook = Plugin.GameInterop.HookFromAddress<AgentVoidDelegate>(vtable[VfHide], HideDetour);
            onGameEventHook = Plugin.GameInterop.HookFromAddress<OnGameEventDelegate>(vtable[VfOnGameEvent], OnGameEventDetour);

            receiveEventHook.Enable();
            showHook.Enable();
            showFromLuaHook.Enable();
            hideHook.Enable();
            onGameEventHook.Enable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "PreviewLimit: failed to hook AgentHousingCatalogPreview.");
        }
    }

    private AtkValue* ReceiveEventDetour(AgentInterface* agent, AtkValue* returnValue, AtkValue* values, uint valueCount, ulong eventKind)
    {
        var args = Enabled ? FormatValues(values, valueCount) : string.Empty;
        var result = receiveEventHook!.Original(agent, returnValue, values, valueCount, eventKind);
        if (Enabled)
            Add($"ReceiveEvent kind={eventKind} [{args}]");
        return result;
    }

    private void ShowDetour(AgentInterface* agent)
    {
        showHook!.Original(agent);
        if (Enabled)
            Add("Show");
    }

    private void ShowFromLuaDetour(AgentInterface* agent, int id, int* args, long argCount)
    {
        var text = new StringBuilder();
        if (Enabled && args != null)
        {
            for (var i = 0; i < argCount && i < 16; i++)
                text.Append(i == 0 ? string.Empty : ", ").Append(args[i]);
        }

        showFromLuaHook!.Original(agent, id, args, argCount);
        if (Enabled)
            Add($"ShowFromLua id={id} [{text}]");
    }

    private void HideDetour(AgentInterface* agent)
    {
        hideHook!.Original(agent);
        if (Enabled)
            Add("Hide");
    }

    private void OnGameEventDetour(AgentInterface* agent, int gameEvent)
    {
        onGameEventHook!.Original(agent, gameEvent);
        if (Enabled)
            Add($"OnGameEvent {gameEvent}");
    }

    private void Add(string what)
    {
        try
        {
            var line =
                $"{DateTime.Now:HH:mm:ss.fff} {what} | {AgentProbe.ReadName()} row={AgentProbe.ReadUInt(AgentProbe.RowIdOffset)} " +
                $"pos=({AgentProbe.ReadFloat(AgentProbe.TransformOffset):F2}, {AgentProbe.ReadFloat(AgentProbe.TransformOffset + 4):F2}, " +
                $"{AgentProbe.ReadFloat(AgentProbe.TransformOffset + 8):F2}) rot={AgentProbe.ReadFloat(AgentProbe.TransformOffset + 0x10):F2} " +
                $"model=0x{AgentProbe.ReadPointer(AgentProbe.ModelPointerOffset):X}";

            log.Add(line);
            if (log.Count > MaxLog)
                log.RemoveAt(0);

            Plugin.Log.Debug($"PreviewLimit agent: {line}");
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "PreviewLimit: failed to log agent event.");
        }
    }

    private static string FormatValues(AtkValue* values, uint count)
    {
        if (values == null)
            return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < count && i < 16; i++)
        {
            if (i > 0)
                sb.Append(", ");

            var v = values[i];
            sb.Append(v.Type switch
            {
                AtkValueType.Int => $"i:{v.Int}",
                AtkValueType.UInt => $"u:{v.UInt}",
                AtkValueType.Bool => $"b:{v.Byte != 0}",
                AtkValueType.Float => $"f:{v.Float:G4}",
                AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString => $"s:\"{v.String}\"",
                _ => $"{v.Type}:0x{v.UInt64:X}",
            });
        }

        return sb.ToString();
    }
}
