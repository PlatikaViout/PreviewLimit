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
    private readonly PinListWindow pinListWindow;

    // The list was opened automatically by preview mode, so it closes with it.
    private bool pinListOpenedByPreview;

    public Plugin()
    {
        previewTracker = new PreviewTracker();
        previewPinner = new PreviewPinner(previewTracker);
        pinListWindow = new PinListWindow(previewPinner);

        WindowSystem.AddWindow(pinListWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the pinned previews list."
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
        pinListWindow.Dispose();
        previewPinner.Dispose();
        previewTracker.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        ToggleList();
    }

    /// <summary>Opened by hand: the list stays open when preview mode ends.</summary>
    private void ToggleList()
    {
        pinListWindow.Toggle();
        pinListOpenedByPreview = false;
    }
}
