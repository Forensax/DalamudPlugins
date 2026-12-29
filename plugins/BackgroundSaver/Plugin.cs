using System.Diagnostics;
using Dalamud.Configuration;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BackgroundSaver;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public int FramesPerSecond { get; set; } = 2;
}

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/bgsaver";
    private const string Usage = "/bgsaver 切换节能，on 开启，off 关闭，fps 1–30 设置帧率，status 查看状态，trim 手动修剪一次工作集。";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IChatGui chat;
    private readonly Configuration config;
    private readonly PowerProfile profile;
    private bool initialRecovery = true;
    private long lastFrame;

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
        framework.Update += LimitFrame;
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
        else profile.Restore();
    }

    private void LimitFrame(IFramework _)
    {
        if (initialRecovery)
        {
            initialRecovery = false;
            try { if (profile.Idle) profile.Recover(); }
            catch (Exception e) { chat.Print("[后台节能] " + e.Message); }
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

    public void Dispose()
    {
        framework.Update -= LimitFrame;
        commands.RemoveHandler(Command);
        if (framework.IsInFrameworkUpdateThread) profile.Dispose();
        else if (framework.IsFrameworkUnloading) profile.DeferToNextLoad();
        else framework.RunOnFrameworkThread(profile.Dispose).GetAwaiter().GetResult();
    }
}
