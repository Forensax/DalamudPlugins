using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BackgroundSaver;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public string RestoreMonitor { get; set; } = "";
    public bool ApplyMonitorOnStartup { get; set; } = true;
    public int FramesPerSecond { get; set; } = 2;
}

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/bgsaver";
    private const string Usage = "/bgsaver 切换节能，on 开启，off 关闭，fps 1–30 设置帧率，status 查看状态，trim 修剪工作集，config 打开设置。";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IChatGui chat;
    private readonly Configuration config;
    private readonly PowerProfile profile;
    private bool initialRecovery = true;
    private long lastFrame;
    private bool settingsOpen;
    private (string Device, string Label)[] monitors = [];

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commands,
        IFramework framework, IChatGui chat, IGameConfig gameConfig)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.framework = framework;
        this.chat = chat;
        profile = new PowerProfile(new GameDisplay(gameConfig), pluginInterface.ConfigDirectory.FullName);
        profile.Notify = message => chat.Print("[后台节能] " + message);
        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.FramesPerSecond = Math.Clamp(config.FramesPerSecond, 1, 30);
        if (!commands.AddHandler(Command, new CommandInfo(HandleCommand) { HelpMessage = Usage }))
            throw new InvalidOperationException("无法注册 /bgsaver。");
        profile.RestoreMonitor = config.RestoreMonitor ?? "";
        framework.Update += LimitFrame;
        pluginInterface.UiBuilder.Draw += DrawSettings;
        pluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
    }

    private void HandleCommand(string command, string arguments)
    {
        try { Execute(arguments); }
        catch (Exception e) { chat.Print("[后台节能] " + e.Message); }
    }

    private void Execute(string arguments)
    {
        var parts = arguments.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (parts)
        {
            case []:
                SetEnabled(profile.Idle);
                break;
            case ["on"]:
                SetEnabled(true);
                break;
            case ["off"]:
                SetEnabled(false);
                break;
            case ["fps", var value] when int.TryParse(value, out var fps) && fps is >= 1 and <= 30:
                config.FramesPerSecond = fps;
                pluginInterface.SavePluginConfig(config);
                break;
            case ["config"]:
                OpenSettings();
                return;
            case ["trim"]:
                chat.Print("[后台节能] " + WorkingSet.TrimOnce());
                return;
            case ["status"]:
                break;
            default:
                chat.Print("[后台节能] " + Usage);
                return;
        }

        chat.Print($"[后台节能] {profile.Status}，节能帧率 {config.FramesPerSecond} FPS。");
    }

    private void SetEnabled(bool value)
    {
        lastFrame = 0;
        if (value) profile.Enable();
        else profile.Disable();
    }

    private void LimitFrame(IFramework _)
    {
        if (initialRecovery)
        {
            try
            {
                if (profile.Idle && profile.DisplayBusy) return;
                initialRecovery = false;
                if (profile.Idle && !profile.Recover() && config.ApplyMonitorOnStartup)
                    profile.ApplyPreferredMonitor();
            }
            catch (Exception e)
            {
                initialRecovery = false;
                chat.Print("[后台节能] " + e.Message);
            }
        }
        profile.Tick();
        if (!profile.Active)
            return;

        // 从上一帧放行时刻计时，游戏本身花掉的帧时间计入预算。
        if (lastFrame != 0)
        {
            var remaining = 1000.0 / config.FramesPerSecond
                - Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds;
            if (remaining > 0)
                Thread.Sleep((int)Math.Ceiling(remaining));
        }
        lastFrame = Stopwatch.GetTimestamp();
    }

    private void OpenSettings()
    {
        monitors = GameDisplay.MonitorChoices();
        settingsOpen = true;
    }

    private void DrawSettings()
    {
        if (!settingsOpen) return;
        if (ImGui.Begin("后台节能设置###BackgroundSaverSettings", ref settingsOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var current = profile.RestoreMonitor;
            var label = current switch
            {
                "" => "开启节能时所在的屏幕",
                GameDisplay.Primary => "Windows 主屏",
                _ => Array.Find(monitors, m => m.Device == current).Label ?? current
            };
            if (ImGui.BeginCombo("恢复屏幕", label))
            {
                DrawMonitorChoice("", "开启节能时所在的屏幕", current);
                DrawMonitorChoice(GameDisplay.Primary, "Windows 主屏", current);
                foreach (var (device, name) in GameDisplay.MonitorChoices())
                    DrawMonitorChoice(device, name, current);
                ImGui.EndCombo();
            }
            var startup = config.ApplyMonitorOnStartup;
            if (ImGui.Checkbox("游戏启动后也移到所选屏幕", ref startup))
            {
                config.ApplyMonitorOnStartup = startup;
                pluginInterface.SavePluginConfig(config);
            }
            ImGui.BeginDisabled(!profile.Idle || current.Length == 0);
            if (ImGui.Button("移到恢复屏幕"))
                _ = framework.RunOnFrameworkThread(() =>
                {
                    try { profile.ApplyPreferredMonitor(); }
                    catch (Exception e) { chat.Print("[后台节能] " + e.Message); }
                });
            ImGui.EndDisabled();
        }
        ImGui.End();
    }

    private void DrawMonitorChoice(string device, string label, string current)
    {
        if (!ImGui.Selectable(label, current == device)) return;
        config.RestoreMonitor = device;
        profile.RestoreMonitor = device;
        pluginInterface.SavePluginConfig(config);
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        pluginInterface.UiBuilder.Draw -= DrawSettings;
        framework.Update -= LimitFrame;
        commands.RemoveHandler(Command);
        if (framework.IsInFrameworkUpdateThread) profile.Dispose();
        else if (framework.IsFrameworkUnloading) profile.DeferToNextLoad();
        else framework.RunOnFrameworkThread(profile.Dispose).GetAwaiter().GetResult();
    }
}
