using BackgroundSaver;

var directory = Path.Combine(AppContext.BaseDirectory, "run-" + Guid.NewGuid().ToString("N"));
var journal = Path.Combine(directory, "display-restore.json");
foreach (var mode in new uint[] { 0, 1, 2 })
{
    var game = new Display(mode);
    var original = new Dictionary<string, uint>(game.Values);
    var placement = game.Placement;
    using var profile = new PowerProfile(game, directory);
    profile.Enable();
    Check(game.Values["IsSndMaster"] == 1 && game.Values["SoundMaster"] == 37);
    var firstJournal = File.ReadAllBytes(journal);
    profile.Tick();
    Check(profile.Active && game.Size == (1280, 720) && game.Values["GraphicsRezoScale"] == 50);
    profile.Enable();
    Check(firstJournal.SequenceEqual(File.ReadAllBytes(journal)));
    game.MoveToSideScreen();
    profile.Disable();
    Check(game.Values["IsSndMaster"] == 0);
    Finish(profile);
    Check(game.MonitorDevice == "original");
    Check(game.Placement.Left == placement.Left && original.All(x => game.Values[x.Key] == x.Value));
    Check(!File.Exists(journal));

    // A write that fails midway must not replace the original snapshot.
    game.FailOnce = "GraphicsRezoScale";
    try { profile.Enable(); throw new Exception("expected simulated error"); }
    catch (IOException) { }
    Finish(profile);
    Check(original.All(x => game.Values[x.Key] == x.Value));

    // Restart recovery from the actual serialized record, with stale mode and graphics values.
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(firstJournal)!.AsObject();
    legacy.Remove("MonitorDevice");
    legacy["Settings"]!.AsObject().Remove("IsSndMaster");
    File.WriteAllText(journal, legacy.ToJsonString());
    game.MoveToSideScreen();
    game.Values["ScreenMode"] = 0;
    game.Values["SSAO_DX11"] = 0;
    game.ChangeMode(0, 1280, 720, 0);
    using var restarted = new PowerProfile(game, directory);
    // The previous version already restored the mode on the wrong monitor and timed out.
    game.Values["ScreenMode"] = mode;
    game.ChangeMode(mode, 1406, 782, 165);
    restarted.Recover();
    game.Busy = true;
    restarted.Tick();
    Check(File.Exists(journal));
    game.Busy = false;
    Finish(restarted);
    Check(original.All(x => game.Values[x.Key] == x.Value));
    Check(!File.Exists(journal) && game.MonitorDevice == "original");

    game.Values["IsSndMaster"] = 1;
    profile.Enable();
    profile.Disable(); // cancel while the requested mode is still being applied
    Check(game.Values["IsSndMaster"] == 0 && game.Values["SoundMaster"] == 37);
    Finish(profile);
}
// With an explicit portrait destination, verify its dimensions instead of the source's.
var borderless = new Display(2);
using (var profile = new PowerProfile(borderless, directory) { RestoreMonitor = "secondary" })
{
    profile.Enable();
    profile.Tick();
    profile.Disable();
    Finish(profile);
    Check(borderless.MonitorDevice == "secondary" && borderless.Size == (1080, 1920));
    profile.RestoreMonitor = "original";
    profile.ApplyPreferredMonitor();
    Finish(profile);
    Check(borderless.MonitorDevice == "original" && borderless.Size == (2560, 1440));
}
File.Delete(Path.Combine(directory, "display.lock"));
Directory.Delete(directory);
Console.WriteLine("Passed: three display modes, 720p, exact settings restore, repeat enable, partial failure, recovery and rapid off.");

static void Finish(PowerProfile profile)
{
    for (var i = 0; i < 12; i++) profile.Tick();
    Check(profile.Idle);
}
static void Check(bool result)
{
    if (!result) throw new Exception("Display round trip failed.");
}

internal sealed class Display(uint originalMode) : IGameDisplay
{
    public Dictionary<string, uint> Values = new()
    {
        ["ScreenMode"] = originalMode, ["ScreenWidth"] = 1406, ["ScreenHeight"] = 782,
        ["FullScreenWidth"] = 2560, ["FullScreenHeight"] = 1440, ["Refreshrate"] = 165,
        ["IsSndMaster"] = 0, ["SoundMaster"] = 37, ["ScreenLeft"] = 42, ["ScreenTop"] = 17, ["SSAO_DX11"] = 6, ["GraphicsRezoScale"] = 90
    };
    public string MonitorDevice { get; private set; } = "original";
    public void MoveToSideScreen() => MonitorDevice = "secondary";
    public bool OnOriginalMonitor(Snapshot snapshot) =>
        MonitorDevice == (snapshot.MonitorDevice ?? (snapshot.Placement.Left == 42 ? "original" : "secondary"));
    public Snapshot ForRestoreMonitor(Snapshot original, string preference) =>
        string.IsNullOrEmpty(preference) || preference == original.MonitorDevice ? original : new Snapshot
        {
            Settings = new(original.Settings), Placement = original.Placement, MonitorDevice = preference,
            ClientWidth = preference == "secondary" ? 1080 : 2560,
            ClientHeight = preference == "secondary" ? 1920 : 1440
        };
    public void MoveToOriginalMonitor(Snapshot snapshot)
    {
        if (Values["ScreenMode"] != 0) throw new Exception("must move in windowed mode");
        MonitorDevice = snapshot.MonitorDevice ?? "original";
    }
    public bool Busy { get; set; }
    public string? FailOnce { get; set; }
    public WindowPlacement Placement { get; set; } = new() { Length = 44, Show = 1, Left = 42, Top = 17 };
    public (int Width, int Height) Size { get; private set; } = originalMode == 0 ? (1406, 782) : (2560, 1440);
    public bool TryRead(string key, out uint value) => Values.TryGetValue(key, out value);
    public void Write(string key, uint value)
    {
        if (key == FailOnce) { FailOnce = null; throw new IOException("simulated failure"); }
        Values[key] = value;
    }
    public uint Allowed(string key, uint value) => value;
    public void ChangeMode(uint mode, int width, int height, uint refresh)
    {
        Size = mode == 2 ? (MonitorDevice == "original" ? (2560, 1440) : (1080, 1920)) : (width, height);
        if (mode == 0) Values["ScreenLeft"] = 0;
    }
}
