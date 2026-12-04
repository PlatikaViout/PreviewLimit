using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using PreviewLimit.Housing;
using PreviewLimit.UI;
using System;

namespace PreviewLimit;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/previewlimit";

    [PluginService]
    internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    [PluginService]
    internal static ICommandManager CommandManager { get; private set; } = null!;

    [PluginService]
    internal static IGameInteropProvider GameInterop { get; private set; } = null!;

    [PluginService]
    internal static IFramework Framework { get; private set; } = null!;

    [PluginService]
    internal static IPluginLog Log { get; private set; } = null!;

    [PluginService]
    internal static IObjectTable ObjectTable { get; private set; } = null!;

    [PluginService]
    internal static IClientState ClientState { get; private set; } = null!;

    [PluginService]
    internal static IGameGui GameGui { get; private set; } = null!;

    [PluginService]
    internal static ICondition Condition { get; private set; } = null!;

    [PluginService]
    internal static IDataManager DataManager { get; private set; } = null!;

    [PluginService]
    internal static ISigScanner SigScanner { get; private set; } = null!;

    public readonly WindowSystem WindowSystem = new("PreviewLimit");

    private readonly PreviewTracker previewTracker;
    private readonly PreviewPinner previewPinner;
    private readonly AgentEventLogger agentEvents;
    private readonly PinListWindow pinListWindow;
    private readonly PreviewDebugWindow debugWindow;

    // The list was opened automatically by preview mode, so it closes with it.
    private bool pinListOpenedByPreview;

    public Plugin()
    {
        previewTracker = new PreviewTracker();
        previewPinner = new PreviewPinner(previewTracker);
        agentEvents = new AgentEventLogger();
        pinListWindow = new PinListWindow(previewPinner);
        debugWindow = new PreviewDebugWindow(previewTracker, new SnapshotDiff(), previewPinner, agentEvents);

        WindowSystem.AddWindow(pinListWindow);
        WindowSystem.AddWindow(debugWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the pinned previews list. \"/previewlimit debug\" opens the research window."
        });

        // Like the game's preview window: open with preview mode, close with it, unless the user had
        // opened the list themselves.
        previewPinner.PreviewOpened += () =>
        {
            if (pinListWindow.IsOpen)
                return;

            pinListWindow.IsOpen = true;
            pinListOpenedByPreview = true;
        };
        previewPinner.PreviewClosed += () =>
        {
            if (pinListOpenedByPreview)
                pinListWindow.IsOpen = false;

            pinListOpenedByPreview = false;
        };

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleList;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.OpenMainUi -= ToggleList;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        CommandManager.RemoveHandler(CommandName);

        WindowSystem.RemoveAllWindows();
        debugWindow.Dispose();
        pinListWindow.Dispose();
        previewPinner.Dispose();
        agentEvents.Dispose();
        previewTracker.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("debug", StringComparison.OrdinalIgnoreCase))
            debugWindow.Toggle();
        else
            ToggleList();
    }

    /// <summary>Opened by hand: the list stays open when preview mode ends.</summary>
    private void ToggleList()
    {
        pinListWindow.Toggle();
        pinListOpenedByPreview = false;
    }
}
