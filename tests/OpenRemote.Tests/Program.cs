using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Ipc;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;
using OpenRemote.Server.Web;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("LogRingBuffer bounds, filters, and rolling file persistence", TestLogRingBuffer),
    ("ConfigStore loads, normalizes, migrates 9510/9511 -> 9710/9711, and backs up corrupt JSON", TestConfigStore),
    ("AuthService PBKDF2, persistent trusted devices, single-device revoke, and IPv6 rate limit", TestAuthService),
    ("QrSvgGenerator encodes short and long URLs (V1..V9) to matrix and SVG", TestQrGenerator),
    ("RemoteRegistry loads and deletes custom JSON remotes", TestRemoteRegistry),
    ("ActionRouter handles non-destructive actions, numpad keys, monitors, and launch guards", TestActionRouter),
    ("SingleInstanceIpc named pipe roundtrip (user-scoped ACL)", TestNamedPipeIpc),
    ("DiscoveryService UDP broadcast response", TestDiscoveryUdp),
    ("WebHostService HTTP + Cookie WS + Oversized WS DoS guard + Multi-Device Revoke + RateLimit", TestWebHostIntegration)
};

int passed = 0, failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex}");
        failed++;
    }
}

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("Assertion failed: " + msg);
}

static Task TestLogRingBuffer()
{
    var buf = new LogRingBuffer(10);
    for (int i = 0; i < 15; i++) buf.Info("Test", $"msg-{i}");
    var all = buf.Query(50, LogLevel.Trace);
    Assert(all.Count == 10, $"Expected 10 retained entries, got {all.Count}");
    Assert(all[0].Message == "msg-14", "Expected newest message first");
    buf.Warn("Net", "special-warning");
    var filtered = buf.Query(50, LogLevel.Warn, "special");
    Assert(filtered.Count == 1 && filtered[0].Source == "Net", "Filter/level failed");

    var logDir = Path.Combine(Path.GetTempPath(), "OpenRemoteLog_" + Guid.NewGuid().ToString("N"));
    try
    {
        buf.EnableFileLogging(logDir);
        buf.Info("Disk", "persisted-line");
        var dailyFile = Path.Combine(logDir, $"openremote-{DateTimeOffset.Now:yyyy-MM-dd}.log");
        Assert(File.Exists(dailyFile) && File.ReadAllText(dailyFile).Contains("persisted-line", StringComparison.Ordinal), "Daily file log missing entry");

        // Reload previous logs across restarts & verify time-range export
        var reloaded = new LogRingBuffer(50);
        reloaded.EnableFileLogging(logDir);
        var history = reloaded.Query(20, LogLevel.Info, "persisted", TimeSpan.FromHours(12));
        Assert(history.Count >= 1 && history[0].Message == "persisted-line", "Reloaded history missing persisted entry");
        var exported = reloaded.ExportText(LogLevel.Info, "persisted", TimeSpan.FromDays(1));
        Assert(exported.Contains("persisted-line", StringComparison.Ordinal), "ExportText missing persisted entry");
    }
    finally
    {
        if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
    }
    return Task.CompletedTask;
}

static Task TestConfigStore()
{
    var dir = Path.Combine(Path.GetTempPath(), "OpenRemoteTest_" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(dir);
        var legacyPath = Path.Combine(dir, "legacy.json");
        File.WriteAllText(legacyPath, "{\"serverName\":\"OldBox\",\"httpPort\":9510,\"discoveryPort\":9511}");
        var migrated = new ConfigStore(legacyPath);
        Assert(migrated.Current.HttpPort == AppConfig.DefaultHttpPort, $"Expected migrated HTTP port {AppConfig.DefaultHttpPort}, got {migrated.Current.HttpPort}");
        Assert(migrated.Current.DiscoveryPort == AppConfig.DefaultDiscoveryPort, $"Expected migrated Discovery port {AppConfig.DefaultDiscoveryPort}, got {migrated.Current.DiscoveryPort}");
        Assert(migrated.Current.ConfigVersion == AppConfig.CurrentConfigVersion, "Expected ConfigVersion upgrade");

        var customLegacyPath = Path.Combine(dir, "custom-port.json");
        File.WriteAllText(customLegacyPath, "{\"serverName\":\"CustomPortBox\",\"httpPort\":8888,\"discoveryPort\":8889}");
        var kept = new ConfigStore(customLegacyPath);
        Assert(kept.Current.HttpPort == 8888 && kept.Current.DiscoveryPort == 8889, "Non-legacy ports should be preserved");

        var path = Path.Combine(dir, "config.json");
        var store = new ConfigStore(path);
        Assert(store.Current.HttpPort == 9710 && store.Current.DiscoveryPort == 9711, "Default ports should be 9710/9711");
        store.Update(c =>
        {
            c.HttpPort = 99999; // should clamp to 65535
            c.ServerName = "LivingRoomPC";
            c.SecurityMode = "PIN";
        });
        var reloaded = new ConfigStore(path);
        Assert(reloaded.Current.HttpPort == 65535, "Port clamping failed");
        Assert(reloaded.Current.ServerName == "LivingRoomPC", "ServerName persistence failed");
        Assert(reloaded.Current.SecurityMode == "pin", "SecurityMode normalization failed");

        var corruptPath = Path.Combine(dir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ invalid json !!!");
        var recovered = new ConfigStore(corruptPath);
        Assert(!string.IsNullOrEmpty(recovered.LastLoadWarning), "Expected warning on corrupt config");
        Assert(Directory.GetFiles(dir, "config.corrupt.*.json").Length == 1, "Expected backup of corrupt config");
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
    return Task.CompletedTask;
}

static Task TestAuthService()
{
    var auth = new AuthService();
    var unconfiguredPin = new AppConfig { SecurityMode = "pin", PinHash = string.Empty };
    Assert(auth.TryAuthenticate(unconfiguredPin, null, "anything") == null, "Empty PinHash must fail closed");
    Assert(!auth.ValidateToken(unconfiguredPin, "fake"), "Empty PinHash token validation must fail closed");

    var cfg = new AppConfig { SecurityMode = "pin", PinHash = AuthService.HashSecret("2468") };
    Assert(auth.TryAuthenticate(cfg, null, "0000") == null, "Wrong PIN should fail");
    var session = auth.TryAuthenticate(cfg, null, "2468");
    Assert(session != null && auth.ValidateToken(cfg, session.Token), "Valid PIN token should validate");
    bool revokedFired = false;
    auth.SessionsRevoked += () => revokedFired = true;
    auth.RevokeAll();
    Assert(revokedFired, "SessionsRevoked event should fire");
    Assert(!auth.ValidateToken(cfg, session!.Token), "Revoked token must fail");

    for (int i = 0; i < 4; i++)
    {
        var r = auth.TryAuthenticateWithRateLimit(cfg, "192.168.1.99", null, "wrong");
        Assert(r.Session == null && !r.RateLimited, $"Attempt {i + 1} should not yet rate-limit");
    }
    var fifth = auth.TryAuthenticateWithRateLimit(cfg, "192.168.1.99", null, "wrong");
    Assert(fifth.RateLimited && fifth.RetryAfterSeconds > 0, "5th failure should trigger IP lockout");
    var blockedEvenIfRight = auth.TryAuthenticateWithRateLimit(cfg, "192.168.1.99", null, "2468");
    Assert(blockedEvenIfRight.Session == null && blockedEvenIfRight.RateLimited, "Locked IP must stay blocked even with correct PIN");
    var otherIp = auth.TryAuthenticateWithRateLimit(cfg, "192.168.1.100", null, "2468");
    Assert(otherIp.Session != null && !otherIp.RateLimited, "Different IP should still authenticate");

    cfg.SecurityMode = "users";
    cfg.Users.Add(new UserCredential { Username = "yeasin", PasswordHash = AuthService.HashSecret("secret123") });
    Assert(auth.TryAuthenticate(cfg, "yeasin", "wrong") == null, "Wrong user password should fail");
    Assert(auth.TryAuthenticate(cfg, "YEASIN", "secret123") != null, "Case-insensitive user auth failed");

    // IPv4-mapped IPv6 normalization check
    Assert(AuthService.NormalizeIp("::ffff:192.168.1.50") == "192.168.1.50", "IPv4-mapped IPv6 should normalize");

    // Persistent trusted devices + hashed-only token storage + single-device revoke
    var sessDir = Path.Combine(Path.GetTempPath(), "OpenRemoteSess_" + Guid.NewGuid().ToString("N"));
    try
    {
        var sessPath = Path.Combine(sessDir, "sessions.json");
        var pinCfg = new AppConfig { SecurityMode = "pin", PinHash = AuthService.HashSecret("7777") };
        var a1 = new AuthService(sessPath);
        var phoneA = a1.TryAuthenticate(pinCfg, null, "7777", "Phone A", "192.168.1.10", rememberDevice: true)!;
        var phoneB = a1.TryAuthenticate(pinCfg, null, "7777", "Phone B", "192.168.1.11", rememberDevice: true)!;
        var diskText = File.ReadAllText(sessPath);
        Assert(!diskText.Contains(phoneA.Token, StringComparison.Ordinal), "Raw token must NOT be persisted to disk");

        // Reload in a brand-new AuthService instance (simulating server restart)
        var a2 = new AuthService(sessPath);
        Assert(a2.ValidateToken(pinCfg, phoneA.Token), "Phone A should stay authenticated after restart");
        Assert(a2.ValidateToken(pinCfg, phoneB.Token), "Phone B should stay authenticated after restart");
        Assert(a2.GetTrustedDevices().Count == 2, "Expected 2 persisted trusted devices");

        string? revokedId = null;
        a2.DeviceRevoked += id => revokedId = id;
        Assert(a2.RevokeDevice(phoneA.DeviceId), "Single-device revoke should return true");
        Assert(revokedId == phoneA.DeviceId, "DeviceRevoked event should fire with revoked ID");
        Assert(!a2.ValidateToken(pinCfg, phoneA.Token), "Revoked Phone A token must fail");
        Assert(a2.ValidateToken(pinCfg, phoneB.Token), "Phone B token must remain valid");
    }
    finally
    {
        if (Directory.Exists(sessDir)) Directory.Delete(sessDir, true);
    }
    return Task.CompletedTask;
}

static Task TestQrGenerator()
{
    var url = "http://192.168.1.42:9710/client";
    var matrix = QrSvgGenerator.Encode(url);
    int n = matrix.GetLength(0);
    Assert(n >= 29 && n == matrix.GetLength(1), $"Expected Level-H QR matrix >= 29, got {n}");

    // Verify ISO/IEC 18004 mandatory dark module at (n - 8, 8)
    Assert(matrix[n - 8, 8], "Mandatory QR dark module at (n-8, 8) must be true");

    // Verify Copy 1 & Copy 2 format bits match identically (MSB-to-LSB, no reversal!)
    for (int i = 0; i <= 5; i++)
        Assert(matrix[8, i] == matrix[n - 1 - i, 8], $"Format bit {14 - i} mismatch between top-left and bottom-left");
    Assert(matrix[8, 7] == matrix[n - 7, 8], "Format bit 8 mismatch");
    Assert(matrix[8, 8] == matrix[8, n - 8], "Format bit 7 mismatch");
    Assert(matrix[7, 8] == matrix[8, n - 7], "Format bit 6 mismatch");
    for (int i = 0; i <= 5; i++)
        Assert(matrix[5 - i, 8] == matrix[8, n - 6 + i], $"Format bit {5 - i} mismatch between top-left and top-right");

    // Verify ECC Level H indicator bits are present (valid BCH format word for Level H)
    int fmt = 0;
    for (int i = 0; i <= 5; i++) fmt = (fmt << 1) | (matrix[8, i] ? 1 : 0);
    fmt = (fmt << 1) | (matrix[8, 7] ? 1 : 0);
    fmt = (fmt << 1) | (matrix[8, 8] ? 1 : 0);
    fmt = (fmt << 1) | (matrix[7, 8] ? 1 : 0);
    for (int i = 5; i >= 0; i--) fmt = (fmt << 1) | (matrix[i, 8] ? 1 : 0);
    int unmaskedFmt = fmt ^ 0x5412;
    int eccBits = (unmaskedFmt >> 13) & 0b11;
    Assert(eccBits == 0b10, $"Expected ECC Level H (10), got {Convert.ToString(eccBits, 2)}");

    var (brandedMatrix, supportsOverlay) = QrSvgGenerator.EncodeWithMeta(url, preferBrandedOverlay: true);
    Assert(supportsOverlay && brandedMatrix.GetLength(0) >= 41, $"Branded QR must use V6-H (>=41) for safe center badge ECC budget, got {brandedMatrix.GetLength(0)}");
    Assert(brandedMatrix[brandedMatrix.GetLength(0) - 8, 8], "Mandatory dark module missing on branded V6-H QR");

    var svg = QrSvgGenerator.ToSvg(url);
    Assert(svg.StartsWith("<svg") && svg.Contains("<path") && svg.Contains(">Open<tspan", StringComparison.Ordinal),
        "Branded SVG output invalid or missing OpenRemote center badge");

    // Verify fallback Level M handles long URL (>100 bytes)
    var longUrl = "http://my-very-long-windows-workstation.local.home.arpa:9710/client/?device=living-room-tv-controller&mode=touchpad&v=2";
    var longMatrix = QrSvgGenerator.Encode(longUrl);
    Assert(longMatrix.GetLength(0) >= 45, $"Expected QR V7+ (>=45) for long URL ({longUrl.Length} bytes), got {longMatrix.GetLength(0)}");
    Assert(longMatrix[longMatrix.GetLength(0) - 8, 8], "Mandatory dark module missing on long QR");
    return Task.CompletedTask;
}

static Task TestRemoteRegistry()
{
    var dir = Path.Combine(Path.GetTempPath(), "OpenRemoteReg_" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new ConfigStore(Path.Combine(dir, "config.json"));
        var log = new LogRingBuffer();
        using var reg = new RemoteRegistry(store, log);
        Assert(reg.GetAll().Count >= 9, "Built-in remotes missing");

        var customJson = """
        {
          "id": "custom.test",
          "name": "Test Custom",
          "buttons": [{ "id": "b1", "label": "Hi", "kind": "text", "value": "hello" }]
        }
        """;
        var savedPath = reg.SaveCustomRemote("test.json", customJson);
        Assert(reg.GetAll().Any(r => r.Id == "custom.test"), "Custom remote not loaded");
        Assert(reg.DeleteCustomRemote("custom.test"), "DeleteCustomRemote should return true");
        Assert(!File.Exists(savedPath), "Custom remote file should be deleted");
        Assert(!reg.GetAll().Any(r => r.Id == "custom.test"), "Custom remote should be removed after delete");
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
    return Task.CompletedTask;
}

static Task TestActionRouter()
{
    var dir = Path.Combine(Path.GetTempPath(), "OpenRemoteAct_" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new ConfigStore(Path.Combine(dir, "config.json"));
        store.Update(c => c.DisabledRemotes.Add("openremote.power"));
        var log = new LogRingBuffer();
        using var reg = new RemoteRegistry(store, log);
        var win = new WindowController();
        var router = new ActionRouter(
            store, reg, new InputController(), new AudioController(), win,
            new PowerController(), new ClipboardBridge(), new SystemMonitor(win), log);

        var blocked = router.Execute(new ActionRequest("openremote.power", "power.lock"));
        Assert(!blocked.Ok, "Disabled remote should be rejected");

        var mon = router.Execute(new ActionRequest("openremote.monitor", "monitor.sample"));
        Assert(mon.Ok && mon.Data is SystemTelemetry, "Monitor sample failed");

        var specs = router.Execute(new ActionRequest("openremote.monitor", "monitor.specs"));
        Assert(specs.Ok && specs.Data is DeviceSpecs, "Device specs failed");

        var running = router.Execute(new ActionRequest("openremote.monitor", "apps.running"));
        Assert(running.Ok && running.Data != null, "Running apps failed");

        var killSelf = router.Execute(new ActionRequest("openremote.monitor", "apps.kill", new() { ["pid"] = Environment.ProcessId }));
        Assert(!killSelf.Ok, "Self-PID kill must be blocked");

        var wins = router.Execute(new ActionRequest("openremote.windows", "windows.list"));
        Assert(wins.Ok && wins.Data != null, "Windows list failed");

        var media = router.Execute(new ActionRequest("openremote.media", "media.state"));
        Assert(media.Ok && media.Data != null, "Media state failed");

        var apps = router.Execute(new ActionRequest("openremote.launcher", "launcher.apps"));
        Assert(apps.Ok && apps.Data != null, "Launcher apps failed");

        var clip = router.Execute(new ActionRequest("openremote.clipboard", "clipboard.get"));
        Assert(clip.Ok && clip.Data != null, "Clipboard get failed");

        var shot = router.Execute(new ActionRequest("openremote.power", "power.screenshot"));
        Assert(!shot.Ok, "Disabled power remote should block screenshot");

        store.Update(c => c.DisabledRemotes.Clear());
        var shotOk = router.Execute(new ActionRequest("openremote.power", "power.screenshot"));
        Assert(shotOk.Ok && shotOk.Data != null, "Screen capture failed");

        var badKey = router.Execute(new ActionRequest("openremote.input", "input.key", new() { ["key"] = "nonexistent_key_name" }));
        Assert(!badKey.Ok, "Unmapped key should return Ok=false");

        Assert(InputController.TryResolveVirtualKey("semicolon", out _), "semicolon virtual key missing");
        Assert(InputController.TryResolveVirtualKey("quote", out _), "quote virtual key missing");
        Assert(InputController.TryResolveVirtualKey("lbracket", out _), "lbracket virtual key missing");
        Assert(InputController.TryResolveVirtualKey("rbracket", out _), "rbracket virtual key missing");
        Assert(InputController.TryResolveVirtualKey("backslash", out _), "backslash virtual key missing");
        Assert(InputController.TryResolveVirtualKey("f12", out _), "f12 virtual key missing");
        Assert(InputController.TryResolveVirtualKey("num0", out _), "num0 virtual key missing");
        Assert(InputController.TryResolveVirtualKey("num9", out _), "num9 virtual key missing");
        Assert(InputController.TryResolveVirtualKey("multiply", out _), "multiply virtual key missing");
        Assert(InputController.TryResolveVirtualKey("add", out _), "add virtual key missing");
        Assert(InputController.TryResolveVirtualKey("subtract", out _), "subtract virtual key missing");
        Assert(InputController.TryResolveVirtualKey("decimal", out _), "decimal virtual key missing");
        Assert(InputController.TryResolveVirtualKey("divide", out _), "divide virtual key missing");
        Assert(!InputController.TryResolveVirtualKey("", out _), "Empty key must resolve false");

        var mons = router.Execute(new ActionRequest("openremote.power", "power.monitors"));
        Assert(mons.Ok && mons.Data != null, "power.monitors failed");

        var badScheme = router.Execute(new ActionRequest("openremote.launcher", "launcher.open", new() { ["target"] = "ms-msdt:/id PCWDiagnostic" }));
        Assert(!badScheme.Ok, "Dangerous ms-msdt URI scheme must be blocked");

        var badCtrl = router.Execute(new ActionRequest("openremote.launcher", "launcher.open", new() { ["target"] = "notepad.exe\0bad" }));
        Assert(!badCtrl.Ok, "Control characters in launch target must be blocked");

        var unknown = router.Execute(new ActionRequest("openremote.input", "does.not.exist"));
        Assert(!unknown.Ok, "Unknown action should fail");
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
    return Task.CompletedTask;
}

static async Task TestNamedPipeIpc()
{
    var pipeName = "OpenRemote.TestPipe." + Guid.NewGuid().ToString("N");
    using var ipc = new SingleInstanceIpc(cmd => Task.FromResult("ECHO:" + cmd), pipeName);
    ipc.Start();
    await Task.Delay(100);
    var res = await SingleInstanceIpc.TrySendAsync("STATUS", pipeName);
    Assert(res == "ECHO:STATUS", $"Unexpected pipe response: {res}");
}

static async Task TestDiscoveryUdp()
{
    var dir = Path.Combine(Path.GetTempPath(), "OpenRemoteDisc_" + Guid.NewGuid().ToString("N"));
    try
    {
        int port = GetFreeUdpPort();
        var store = new ConfigStore(Path.Combine(dir, "config.json"));
        store.Update(c => { c.DiscoveryPort = port; c.ServerName = "TestBox"; });
        using var disc = new DiscoveryService(store, new LogRingBuffer());
        disc.Start();
        Assert(disc.IsRunning, "Discovery should be running");

        using var client = new UdpClient();
        var req = Encoding.UTF8.GetBytes("OPENREMOTE_DISCOVER");
        await client.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Loopback, port));
        var recvTask = client.ReceiveAsync();
        var done = await Task.WhenAny(recvTask, Task.Delay(2000));
        Assert(done == recvTask, "Timed out waiting for UDP discovery reply");
        var reply = Encoding.UTF8.GetString(recvTask.Result.Buffer);
        Assert(reply.Contains("TestBox", StringComparison.Ordinal), "Discovery reply missing server name: " + reply);
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}

static async Task TestWebHostIntegration()
{
    var dir = Path.Combine(Path.GetTempPath(), "OpenRemoteWeb_" + Guid.NewGuid().ToString("N"));
    try
    {
        int httpPort = GetFreeTcpPort();
        int discPort = GetFreeUdpPort();
        var store = new ConfigStore(Path.Combine(dir, "config.json"));
        store.Update(c =>
        {
            c.HttpPort = httpPort;
            c.DiscoveryPort = discPort;
            c.SecurityMode = "pin";
            c.PinHash = AuthService.HashSecret("4321");
        });

        var log = new LogRingBuffer();
        var auth = new AuthService();
        using var reg = new RemoteRegistry(store, log);
        var win = new WindowController();
        var audio = new AudioController();
        var monitor = new SystemMonitor(win);
        var router = new ActionRouter(
            store, reg, new InputController(), audio, win,
            new PowerController(), new ClipboardBridge(), monitor, log);
        using var disc = new DiscoveryService(store, log);

        await using var host = new WebHostService(store, auth, reg, router, audio, monitor, disc, log);
        await host.StartAsync();
        Assert(host.IsRunning, "WebHost failed to start: " + host.LastError);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };

        // 1. Unauthenticated /api/remotes must return 401
        var unauth = await http.GetAsync("/api/remotes");
        Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, "Expected 401 when PIN enabled");

        // 2. Login with PIN (verifies HttpOnly SameSite=Strict session cookie + deviceId)
        var loginResp = await http.PostAsync("/api/auth/login",
            new StringContent("{\"secret\":\"4321\",\"deviceLabel\":\"Test Phone\",\"rememberDevice\":true}", Encoding.UTF8, "application/json"));
        Assert(loginResp.IsSuccessStatusCode, "Login failed");
        var setCookie = string.Join(";", loginResp.Headers.TryGetValues("Set-Cookie", out var sc) ? sc : Array.Empty<string>());
        Assert(setCookie.Contains("openremote_session=", StringComparison.Ordinal) && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase),
            "Login must set HttpOnly session cookie");
        var loginJson = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("token").GetString()!;
        var deviceId = loginJson.RootElement.GetProperty("deviceId").GetString()!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 3. Cross-origin Origin header must be rejected (403 CSRF guard)
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/action");
        csrfReq.Headers.Add("Origin", "http://evil.example");
        csrfReq.Content = new StringContent("{\"remoteId\":\"openremote.monitor\",\"action\":\"monitor.sample\"}", Encoding.UTF8, "application/json");
        var csrfResp = await http.SendAsync(csrfReq);
        Assert(csrfResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for cross-origin POST, got {csrfResp.StatusCode}");

        // 4. Reject switching to users mode with zero users configured
        var invalidUsers = await http.PostAsync("/api/system/config",
            new StringContent("{\"securityMode\":\"users\",\"users\":[]}", Encoding.UTF8, "application/json"));
        Assert(invalidUsers.StatusCode == HttpStatusCode.BadRequest, "Empty users list should return 400");

        // 5. Fetch remotes, pairing, PWA manifest/sw, monitor, screenshot, fs/list, & Manager APIs in PIN mode
        var sysRemotesResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/system/remotes"));
        Assert(sysRemotesResp.IsSuccessStatusCode, "Local /api/system/remotes must succeed even in PIN mode without Bearer token");

        var remotesResp = await http.GetAsync("/api/remotes");
        Assert(remotesResp.IsSuccessStatusCode, "Authenticated /api/remotes failed");
        var statusResp = await http.GetAsync("/api/system/status");
        Assert(statusResp.IsSuccessStatusCode, "Local /api/system/status failed");

        var pairingJson = JsonDocument.Parse(await http.GetStringAsync("/api/pairing"));
        Assert(pairingJson.RootElement.GetProperty("deepLink").GetString()!.StartsWith("openremote://connect?", StringComparison.Ordinal), "/api/pairing deepLink invalid");

        var manifestResp = await http.GetAsync("/client/manifest.webmanifest");
        Assert(manifestResp.IsSuccessStatusCode && manifestResp.Content.Headers.ContentType?.MediaType == "application/manifest+json",
            "PWA manifest missing or wrong content-type");
        var swResp = await http.GetAsync("/client/sw.js");
        Assert(swResp.IsSuccessStatusCode && swResp.Content.Headers.ContentType?.MediaType == "application/javascript",
            "Service worker missing or wrong content-type");

        var monitorResp = await http.GetAsync("/api/monitor");
        Assert(monitorResp.IsSuccessStatusCode, "/api/monitor failed");
        var monitorsResp = await http.GetAsync("/api/monitors");
        Assert(monitorsResp.IsSuccessStatusCode, "/api/monitors failed");
        var jpgResp = await http.GetAsync("/api/screen.jpg?monitor=0");
        Assert(jpgResp.IsSuccessStatusCode && jpgResp.Content.Headers.ContentType?.MediaType == "image/jpeg", "/api/screen.jpg failed");
        var jpgBytes = await jpgResp.Content.ReadAsByteArrayAsync();
        Assert(jpgBytes.Length > 100 && jpgBytes[0] == 0xFF && jpgBytes[1] == 0xD8, "Expected valid JPEG header");
        var allJpgResp = await http.GetAsync("/api/screen.jpg?monitor=-1&w=1280&q=68");
        Assert(allJpgResp.IsSuccessStatusCode, "/api/screen.jpg?monitor=-1&w=1280&q=68 failed");

        var installedResp = await http.GetAsync("/api/apps/installed");
        Assert(installedResp.IsSuccessStatusCode, "/api/apps/installed failed");

        var wolPkt = WakeOnLan.BuildMagicPacket("AA:BB:CC:DD:EE:FF");
        Assert(wolPkt.Length == 102 && wolPkt[0] == 0xFF && wolPkt[6] == 0xAA && wolPkt[11] == 0xFF, "WoL magic packet invalid");

        var certDir = Path.Combine(dir, "certs");
        using var cert1 = TlsCertHelper.GetOrCreateSelfSignedCert(certDir);
        using var cert2 = TlsCertHelper.GetOrCreateSelfSignedCert(certDir);
        Assert(cert1.Thumbprint == cert2.Thumbprint, "TLS self-signed cert should be cached & reused");

        var nowPlaying = router.Execute(new ActionRequest("openremote.media", "media.nowplaying"));
        Assert(nowPlaying.Ok && nowPlaying.Data is NowPlayingInfo, "media.nowplaying failed");

        var wolResp = await http.PostAsync("/api/wol",
            new StringContent("{\"mac\":\"AA:BB:CC:DD:EE:FF\"}", Encoding.UTF8, "application/json"));
        Assert(wolResp.IsSuccessStatusCode, "/api/wol failed");

        var runningResp = await http.GetAsync("/api/apps/running");
        Assert(runningResp.IsSuccessStatusCode, "/api/apps/running failed");

        // Multi-device listing & rename endpoint
        var devListTxt = await http.GetStringAsync("/api/system/devices");
        Assert(devListTxt.Contains(deviceId, StringComparison.Ordinal) && devListTxt.Contains("Test Phone", StringComparison.Ordinal),
            "/api/system/devices missing paired device");
        var renResp = await http.PostAsync($"/api/system/devices/{deviceId}/rename",
            new StringContent("{\"deviceLabel\":\"Renamed Phone\"}", Encoding.UTF8, "application/json"));
        Assert(renResp.IsSuccessStatusCode, "Device rename failed");

        var drivesResp = await http.GetStringAsync("/api/fs/list");
        Assert(drivesResp.Contains("\"ok\":true", StringComparison.Ordinal), "/api/fs/list drives failed");
        var dirResp = await http.GetStringAsync($"/api/fs/list?path={Uri.EscapeDataString(dir)}");
        Assert(dirResp.Contains("\"ok\":true", StringComparison.Ordinal), "/api/fs/list dir failed");
        var missingDir = await http.GetAsync($"/api/fs/list?path={Uri.EscapeDataString(Path.Combine(dir, "nope"))}");
        Assert(missingDir.StatusCode == HttpStatusCode.NotFound, "Missing dir should return 404");

        // File Browser mkdir -> rename -> list filter -> delete + drive root delete protection
        var mkdirResp = await http.PostAsync("/api/fs/mkdir",
            new StringContent($"{{\"parentPath\":{JsonSerializer.Serialize(dir)},\"name\":\"NewFolder\"}}", Encoding.UTF8, "application/json"));
        Assert(mkdirResp.IsSuccessStatusCode, "/api/fs/mkdir failed");
        var createdDir = Path.Combine(dir, "NewFolder");
        var renamedDir = Path.Combine(dir, "RenamedFolder");
        var renFsResp = await http.PostAsync("/api/fs/rename",
            new StringContent($"{{\"path\":{JsonSerializer.Serialize(createdDir)},\"newName\":\"RenamedFolder\"}}", Encoding.UTF8, "application/json"));
        Assert(renFsResp.IsSuccessStatusCode && Directory.Exists(renamedDir), "/api/fs/rename failed");
        var filteredFs = await http.GetStringAsync($"/api/fs/list?path={Uri.EscapeDataString(dir)}&sort=date&q=Renamed");
        Assert(filteredFs.Contains("RenamedFolder", StringComparison.Ordinal), "/api/fs/list filter/sort failed");
        var delRoot = await http.DeleteAsync($"/api/fs/item?path={Uri.EscapeDataString(Path.GetPathRoot(dir)!)}");
        Assert(!delRoot.IsSuccessStatusCode, "Drive root delete must be rejected");
        var delFs = await http.DeleteAsync($"/api/fs/item?path={Uri.EscapeDataString(renamedDir)}");
        Assert(delFs.IsSuccessStatusCode && !Directory.Exists(renamedDir), "/api/fs/item delete failed");

        var customSave = await http.PostAsync("/api/system/remotes/custom",
            new StringContent("{\"fileName\":\"demo.json\",\"json\":\"{\\\"id\\\":\\\"custom.demo\\\",\\\"name\\\":\\\"Demo\\\",\\\"buttons\\\":[{\\\"id\\\":\\\"k\\\",\\\"label\\\":\\\"Empty\\\",\\\"kind\\\":\\\"key\\\",\\\"value\\\":\\\"\\\"}]}\"}", Encoding.UTF8, "application/json"));
        Assert(customSave.IsSuccessStatusCode, "Save custom remote failed");
        var customDel = await http.DeleteAsync("/api/system/remotes/custom/custom.demo");
        Assert(customDel.IsSuccessStatusCode, "Delete custom remote endpoint failed");

        var clientHtml = await http.GetStringAsync("/client/");
        Assert(clientHtml.Contains("OpenRemote", StringComparison.Ordinal) && clientHtml.Contains("manifest.webmanifest", StringComparison.Ordinal), "/client HTML missing PWA manifest link");
        var webMgrResp = await http.GetAsync("/web/");
        Assert(webMgrResp.StatusCode == HttpStatusCode.NotFound, "/web manager should be removed (404)");

        // 6. WebSocket cookie auth (no token in URL!), ping/pong, action ack, oversized WS DoS guard
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Cookie", $"openremote_session={token}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/ws"), CancellationToken.None);
        var buf = new byte[8192];
        var hello = await ws.ReceiveAsync(buf, CancellationToken.None);
        var helloTxt = Encoding.UTF8.GetString(buf, 0, hello.Count);
        Assert(helloTxt.Contains("\"type\":\"hello\"", StringComparison.Ordinal), "Expected hello frame");

        var pingBytes = Encoding.UTF8.GetBytes("{\"type\":\"ping\"}");
        await ws.SendAsync(pingBytes, WebSocketMessageType.Text, true, CancellationToken.None);
        var pong = await ws.ReceiveAsync(buf, CancellationToken.None);
        var pongTxt = Encoding.UTF8.GetString(buf, 0, pong.Count);
        Assert(pongTxt.Contains("\"type\":\"pong\"", StringComparison.Ordinal), "Expected pong frame");

        var actionBytes = Encoding.UTF8.GetBytes("{\"type\":\"action\",\"id\":\"a1\",\"remoteId\":\"openremote.monitor\",\"action\":\"monitor.sample\"}");
        await ws.SendAsync(actionBytes, WebSocketMessageType.Text, true, CancellationToken.None);
        string ackTxt = string.Empty;
        for (int i = 0; i < 4; i++)
        {
            var r = await ws.ReceiveAsync(buf, CancellationToken.None);
            var s = Encoding.UTF8.GetString(buf, 0, r.Count);
            if (s.Contains("\"type\":\"ack\"", StringComparison.Ordinal)) { ackTxt = s; break; }
        }
        Assert(ackTxt.Contains("\"action\":\"monitor.sample\"", StringComparison.Ordinal), "WS ack should carry action name: " + ackTxt);

        // Oversized WebSocket message (>256 KB) must close with MessageTooBig (1009)
        using var bigWs = new ClientWebSocket();
        bigWs.Options.SetRequestHeader("Cookie", $"openremote_session={token}");
        await bigWs.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/ws"), CancellationToken.None);
        await bigWs.ReceiveAsync(buf, CancellationToken.None); // hello
        var bigPayload = new byte[300 * 1024];
        Array.Fill(bigPayload, (byte)'A');
        try { await bigWs.SendAsync(bigPayload, WebSocketMessageType.Text, true, CancellationToken.None); } catch { }
        WebSocketReceiveResult? bigClose = null;
        try
        {
            for (int i = 0; i < 4; i++)
            {
                bigClose = await bigWs.ReceiveAsync(buf, new CancellationTokenSource(2000).Token);
                if (bigClose.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch { }
        Assert(bigClose?.MessageType == WebSocketMessageType.Close && bigClose.CloseStatus == WebSocketCloseStatus.MessageTooBig,
            $"Expected MessageTooBig (1009) on >256KB WS frame, got {bigClose?.MessageType} / {bigClose?.CloseStatus}");

        // Saving users mode + verifying login works and unchanged config save doesn't revoke
        var setUsers = await http.PostAsync("/api/system/config",
            new StringContent("{\"securityMode\":\"users\",\"users\":[{\"username\":\"phone1\",\"password\":\"pw123\"}]}", Encoding.UTF8, "application/json"));
        Assert(setUsers.IsSuccessStatusCode, "Switching to users mode failed");

        WebSocketReceiveResult? closeRes = null;
        for (int i = 0; i < 5; i++)
        {
            closeRes = await ws.ReceiveAsync(buf, new CancellationTokenSource(2000).Token);
            if (closeRes.MessageType == WebSocketMessageType.Close) break;
        }
        Assert(closeRes?.MessageType == WebSocketMessageType.Close && closeRes.CloseStatus == (WebSocketCloseStatus)4001,
            $"Expected WS close 4001 after session revocation, got {closeRes?.MessageType} / {closeRes?.CloseStatus}");

        var userLogin = await http.PostAsync("/api/auth/login",
            new StringContent("{\"username\":\"phone1\",\"secret\":\"pw123\"}", Encoding.UTF8, "application/json"));
        Assert(userLogin.IsSuccessStatusCode, "User account login failed");
        var userToken = JsonDocument.Parse(await userLogin.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
        Assert(auth.ValidateToken(store.Current, userToken), "User session token should validate");

        // Saving server name without touching users must NOT revoke user sessions
        var renameResp = await http.PostAsync("/api/system/config",
            new StringContent("{\"serverName\":\"RenamedPC\",\"users\":[{\"username\":\"phone1\",\"password\":\"\"}]}", Encoding.UTF8, "application/json"));
        Assert(renameResp.IsSuccessStatusCode, "Rename config update failed");
        Assert(auth.ValidateToken(store.Current, userToken), "Unchanged users list should not revoke active user sessions");

        // 7. Login rate limiting over HTTP returns 429
        for (int i = 0; i < 4; i++)
        {
            var bad = await http.PostAsync("/api/auth/login",
                new StringContent("{\"secret\":\"wrong\"}", Encoding.UTF8, "application/json"));
            Assert(bad.StatusCode == HttpStatusCode.Unauthorized, $"Expected 401 before lockout, got {bad.StatusCode}");
        }
        var locked = await http.PostAsync("/api/auth/login",
            new StringContent("{\"secret\":\"wrong\"}", Encoding.UTF8, "application/json"));
        Assert((int)locked.StatusCode == 429, $"Expected 429 TooManyRequests, got {(int)locked.StatusCode}");
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}

static int GetFreeTcpPort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

static int GetFreeUdpPort()
{
    using var u = new UdpClient(0);
    return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
}
