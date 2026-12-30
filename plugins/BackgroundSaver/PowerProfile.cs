using System.Text.Json;

namespace BackgroundSaver;

internal sealed class PowerProfile(IGameDisplay game, string directory) : IDisposable
{
    private const string MasterMute = "IsSndMaster";
    private enum Stage { Idle, Applying, Active, PrepareMonitor, MoveMonitor, RestoreMode, RestorePlacement, Verify, Failed }
    private Stage stage;
    private Snapshot? saved;
    private Snapshot? destination;
    public string RestoreMonitor { get; set; } = "";
    private FileStream? lease;
    private long deadline;
    private int matchingFrames;
    private int monitorRetries;
    private Dictionary<string, uint> targets = new();
    private readonly string journal = Path.Combine(directory, "display-restore.json");
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static readonly string[] DisplayKeys = ["ScreenLeft", "ScreenTop", "ScreenWidth", "ScreenHeight",
        "FullScreenWidth", "FullScreenHeight", "Refreshrate", "ScreenMode"];
    private static readonly string[] Lowest = """
        AntiAliasing_DX11 TextureFilterQuality_DX11 TextureAnisotropicQuality_DX11 SSAO_DX11 Glare_DX11
        DistortionWater_DX11 DepthOfField_DX11 RadialBlur_DX11 Vignetting_DX11 GrassQuality_DX11
        TranslucentQuality_DX11 ShadowSoftShadowType_DX11 ShadowTextureSizeType_DX11 ShadowCascadeCountType_DX11
        ShadowVisibilityTypeSelf_DX11 ShadowVisibilityTypeParty_DX11 ShadowVisibilityTypeOther_DX11 ShadowVisibilityTypeEnemy_DX11
        PhysicsTypeSelf_DX11 PhysicsTypeParty_DX11 PhysicsTypeOther_DX11 PhysicsTypeEnemy_DX11 ReflectionType_DX11
        WaterWet_DX11 ParallaxOcclusion_DX11 Tessellation_DX11 GlareRepresentation_DX11 GrassEnableDynamicInterference
        TextureRezoType ShadowLightValidType GraphicsRezoUpscaleType DynamicRezoType CharaLight
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    public bool Active => stage == Stage.Active;
    public bool Idle => stage == Stage.Idle;
    private bool Requested => stage is Stage.Applying or Stage.Active;
    public string Status => stage switch
    {
        Stage.Idle => "已关闭", Stage.Active => "已开启（720p 窗口）", Stage.Applying => "正在切换",
        Stage.Failed => "恢复未完成，使用 /bgsaver off 重试", _ => "正在恢复"
    };
    public Action<string>? Notify { get; set; }

    private void Lock()
    {
        Directory.CreateDirectory(directory);
        lease ??= new FileStream(Path.Combine(directory, "display.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    public bool DisplayBusy => game.Busy;

    public bool Recover()
    {
        if (!File.Exists(journal)) return false;
        Lock();
        var recovered = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(journal), Json)
            ?? throw new InvalidDataException("恢复记录为空");
        if (DisplayKeys.Any(k => !recovered.Settings.ContainsKey(k)) || recovered.Settings["ScreenMode"] > 2
            || recovered.ClientWidth <= 0 || recovered.ClientHeight <= 0 || recovered.Placement.Length == 0) throw new InvalidDataException("恢复记录不完整");
        saved = recovered;
        Restore();
        return true;
    }

    private uint Read(string key) => game.TryRead(key, out var value) ? value
        : throw new InvalidOperationException("无法读取 " + key);
    private void Write(string key, uint value)
    {
        if (Read(key) != value) game.Write(key, value);
    }

    private Snapshot Capture()
    {
        var size = game.Size;
        if (size.Width <= 0 || size.Height <= 0) throw new InvalidOperationException("请在窗口可见时操作");
        var original = new Snapshot
        {
            MonitorDevice = game.MonitorDevice, Placement = game.Placement,
            ClientWidth = size.Width, ClientHeight = size.Height
        };
        foreach (var key in DisplayKeys) original.Settings[key] = Read(key);
        if (original.Settings["ScreenMode"] > 2) throw new InvalidOperationException("未知的显示模式");
        return original;
    }

    public void ApplyPreferredMonitor()
    {
        if (!Idle || string.IsNullOrEmpty(RestoreMonitor)) return;
        Lock();
        try
        {
            if (Recover()) return;
            var original = Capture();
            if (game.OnOriginalMonitor(game.ForRestoreMonitor(original, RestoreMonitor))) return;
            SaveJournal(original, false);
            saved = original;
            Restore();
        }
        finally { if (saved == null) Release(); }
    }

    public void Enable()
    {
        if (Requested) return;
        if (stage != Stage.Idle) throw new InvalidOperationException(Status);
        Lock();
        try
        {
            if (File.Exists(journal)) { Recover(); return; }
            if (game.Busy) throw new InvalidOperationException("请等待当前显示模式切换完成");
            var original = Capture();
            targets = new();
            void Target(string key, uint value)
            {
                if (!game.TryRead(key, out var old)) return;
                original.Settings[key] = old;
                targets[key] = game.Allowed(key, value);
            }
            foreach (var key in Lowest) Target(key, 0);
            foreach (var key in new[] { "LodType_DX11", "OcclusionCulling_DX11", "ShadowLOD_DX11", "ShadowBgLOD" }) Target(key, 1);
            Target("GraphicsRezoScale", 50);
            original.Settings[MasterMute] = Read(MasterMute);
            targets[MasterMute] = 1;
            SaveJournal(original, false);
            saved = original;
            foreach (var (key, value) in targets) Write(key, value);
            var normal = original.Placement;
            if (normal.Show != 1) { normal.Show = 1; normal.Flags = 0; game.Placement = normal; }
            Write("ScreenWidth", 1280);
            Write("ScreenHeight", 720);
            Write("ScreenMode", 0);
            game.ChangeMode(0, 1280, 720, 0);
            Begin(Stage.Applying);
        }
        catch
        {
            if (saved != null) Restore();
            else Release();
            throw;
        }
    }

    private void SaveJournal(Snapshot snapshot, bool replace)
    {
        using (var file = File.Create(journal + ".tmp"))
        {
            JsonSerializer.Serialize(file, snapshot, Json);
            file.Flush(true);
        }
        File.Move(journal + ".tmp", journal, replace);
    }

    public void Disable()
    {
        Restore();
        // Older journals predate audio control. Leave those sessions' sound alone.
        if (saved == null || !saved.Settings.TryGetValue(MasterMute, out var previous)) return;
        if (previous != 0)
        {
            saved.Settings[MasterMute] = 0;
            try { SaveJournal(saved, true); }
            catch { saved.Settings[MasterMute] = previous; throw; }
        }
        Write(MasterMute, 0);
    }

    private void Begin(Stage next)
    {
        stage = next;
        matchingFrames = 0;
        deadline = Environment.TickCount64 + 15000;
    }

    public void Restore()
    {
        if (saved == null) { Recover(); return; }
        if (stage is Stage.PrepareMonitor or Stage.MoveMonitor or Stage.RestoreMode or Stage.RestorePlacement or Stage.Verify) return;
        destination = null;
        monitorRetries = 0;
        Begin(Stage.PrepareMonitor);
    }

    // Let the client's queued display operations finish before restoring the normal window rectangle.
    public void Tick()
    {
        if (stage is Stage.Idle or Stage.Active or Stage.Failed) return;
        try
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("游戏未确认显示设置");
            if (game.Busy) return;
            var s = stage == Stage.Applying ? saved!
                : destination ??= game.ForRestoreMonitor(saved!, RestoreMonitor);
            var values = s.Settings;
            switch (stage)
            {
                case Stage.Applying:
                    if (game.Size != (1280, 720) || Read("ScreenMode") != 0) return;
                    if (targets.Any(kv => Read(kv.Key) != kv.Value)) throw new InvalidOperationException("画质设置未生效");
                    stage = Stage.Active;
                    Notify?.Invoke("已启用节能画质和 1280×720 窗口");
                    break;
                case Stage.PrepareMonitor:
                    if (game.OnOriginalMonitor(s)) { Begin(Stage.RestoreMode); break; }
                    if (Read("ScreenMode") != 0)
                    {
                        Write("ScreenMode", 0);
                        game.ChangeMode(0, 1280, 720, 0);
                    }
                    Begin(Stage.MoveMonitor);
                    break;
                case Stage.MoveMonitor:
                    if (!game.OnOriginalMonitor(s)) game.MoveToOriginalMonitor(s);
                    Begin(Stage.RestoreMode);
                    break;
                case Stage.RestoreMode:
                    if (!game.OnOriginalMonitor(s)) { BeginMonitorRetry(); break; }
                    QueueOriginalMode(s);
                    Begin(Stage.RestorePlacement);
                    break;
                case Stage.RestorePlacement:
                    if (values["ScreenMode"] == 0) game.Placement = s.Placement;
                    // Mode switches can overwrite saved dimensions for inactive display modes.
                    RestoreValues(s);
                    Begin(Stage.Verify);
                    break;
                case Stage.Verify:
                    if (!game.OnOriginalMonitor(s)) { BeginMonitorRetry(); break; }
                    var movedMaximized = !ReferenceEquals(s, saved) && values["ScreenMode"] == 0 && s.Placement.Show == 3;
                    if (!movedMaximized && game.Size != (s.ClientWidth, s.ClientHeight)) { matchingFrames = 0; return; }
                    if (values["ScreenMode"] == 0 && !SamePlacement(game.Placement, s.Placement)) { matchingFrames = 0; return; }
                    if (values.Any(kv => Read(kv.Key) != kv.Value)) { matchingFrames = 0; RestoreValues(s); return; }
                    if (++matchingFrames < 3) return;
                    File.Delete(journal);
                    saved = null;
                    stage = Stage.Idle;
                    Release();
                    Notify?.Invoke("已恢复开启前的画质和显示设置");
                    break;
            }
        }
        catch (Exception e)
        {
            if (stage == Stage.Applying) Restore();
            else stage = Stage.Failed;
            Notify?.Invoke(e.Message + "；" + Status);
        }
    }

    private void BeginMonitorRetry()
    {
        if (++monitorRetries > 2) throw new InvalidOperationException("窗口未能返回原显示器");
        Begin(Stage.PrepareMonitor);
    }

    private static bool SamePlacement(WindowPlacement a, WindowPlacement b) =>
        a.Show == b.Show && a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private void RestoreValues(Snapshot snapshot)
    {
        foreach (var (key, value) in snapshot.Settings.Where(kv => !DisplayKeys.Contains(kv.Key))) Write(key, value);
        foreach (var key in DisplayKeys) Write(key, snapshot.Settings[key]);
    }

    private void QueueOriginalMode(Snapshot snapshot)
    {
        RestoreValues(snapshot);
        var values = snapshot.Settings;
        var mode = values["ScreenMode"];
        int width = (int)values[mode == 1 ? "FullScreenWidth" : "ScreenWidth"];
        int height = (int)values[mode == 1 ? "FullScreenHeight" : "ScreenHeight"];
        game.ChangeMode(mode, width > 0 ? width : snapshot.ClientWidth, height > 0 ? height : snapshot.ClientHeight, values["Refreshrate"]);
    }

    public void DeferToNextLoad() => Release();

    private void Release() { lease?.Dispose(); lease = null; }
    public void Dispose()
    {
        try
        {
            // Unloading can stop frame callbacks before verification. Keep the journal for the next load.
            if (saved != null && !game.Busy && game.OnOriginalMonitor(saved))
            {
                QueueOriginalMode(saved);
                Begin(Stage.RestorePlacement);
                if (!game.Busy && stage == Stage.RestorePlacement) Tick();
                if (!game.Busy && stage == Stage.Verify) Tick();
            }
        }
        finally { Release(); }
    }
}
