using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;

namespace OpenRemote.Server.Web.Endpoints;

internal static class SystemEndpoints
{
    public static void Map(
        WebApplication app,
        WebHostService host,
        ConfigStore config,
        AuthService auth,
        RemoteRegistry registry,
        AudioController audio,
        SystemMonitor monitor,
        DiscoveryService discovery,
        LogRingBuffer log,
        Func<int, FirewallStatus> getFirewallStatus,
        Func<string, string> getCachedQrSvg,
        Action notifyStateChanged)
    {
        app.MapGet("/api/system/status", (HttpContext ctx) =>
        {
            var cfg = config.Current;
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, cfg);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);

            var ips = NetworkHelper.GetLanAddresses();
            var primaryIp = ips.FirstOrDefault()?.IpAddress ?? "127.0.0.1";
            var clientUrl = $"http://{primaryIp}:{cfg.HttpPort}/client";
            return Results.Json(new
            {
                running = host.IsRunning,
                serverName = cfg.ServerName,
                version = AppInfo.Version,
                httpPort = cfg.HttpPort,
                discoveryPort = cfg.DiscoveryPort,
                discoveryRunning = discovery.IsRunning,
                securityMode = cfg.SecurityMode,
                authRequired = auth.RequiresAuth(cfg),
                clientUrl,
                qrSvg = getCachedQrSvg(clientUrl),
                addresses = ips,
                firewall = getFirewallStatus(cfg.HttpPort),
                clients = host.GetConnectedClients(),
                devices = host.GetManagedDevices(),
                telemetry = monitor.Sample(),
                audio = audio.GetState()
            }, WebJson.Options);
        });

        app.MapGet("/api/system/devices", (HttpContext ctx) =>
        {
            var cfg = config.Current;
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, cfg);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            return Results.Json(new { ok = true, devices = host.GetManagedDevices() }, WebJson.Options);
        });

        app.MapPost("/api/system/devices/{deviceId}/rename", async (HttpContext ctx, string deviceId) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            var req = await WebSecurity.ReadJsonBodyAsync<RenameDeviceRequest>(ctx).ConfigureAwait(false);
            if (req == null || string.IsNullOrWhiteSpace(req.DeviceLabel))
                return Results.BadRequest(new { ok = false, message = "Device label is required." });
            var renamed = auth.RenameDevice(deviceId, req.DeviceLabel);
            if (!renamed) return Results.NotFound(new { ok = false, message = "Trusted device not found." });
            notifyStateChanged();
            return Results.Json(new { ok = true }, WebJson.Options);
        });

        app.MapDelete("/api/system/devices/{deviceId}", (HttpContext ctx, string deviceId) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            bool removed = auth.RevokeDevice(deviceId);
            if (removed)
            {
                log.Info("Auth", $"Revoked trusted device {deviceId}");
                notifyStateChanged();
                return Results.Json(new { ok = true }, WebJson.Options);
            }
            return Results.NotFound(new { ok = false, message = "Device not found." });
        });

        app.MapPost("/api/system/devices/revoke-all", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            auth.RevokeAll();
            log.Info("Auth", "Revoked all trusted devices.");
            notifyStateChanged();
            return Results.Json(new { ok = true }, WebJson.Options);
        });

        app.MapGet("/api/system/config", (HttpContext ctx) =>
        {
            var cfg = config.Current;
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, cfg);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);

            return Results.Json(new
            {
                cfg.ServerName,
                cfg.HttpPort,
                cfg.DiscoveryPort,
                cfg.EnableDiscovery,
                cfg.AutoStart,
                cfg.StartMinimized,
                cfg.EnableHttps,
                cfg.SecurityMode,
                hasPin = !string.IsNullOrEmpty(cfg.PinHash),
                users = cfg.Users.Select(u => new { u.Username }).ToList(),
                cfg.TouchpadSensitivity,
                cfg.ScrollSensitivity,
                cfg.InvertScroll,
                cfg.DisabledRemotes,
                cfg.CustomRemotesDirectory,
                cfg.PinnedApps
            }, WebJson.Options);
        });

        app.MapPost("/api/system/config", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var current = config.Current;
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);

            var patch = await WebSecurity.ReadJsonBodyAsync<ConfigPatchRequest>(ctx).ConfigureAwait(false);
            if (patch == null) return Results.BadRequest(new { ok = false, message = "Invalid config payload." });

            if (patch.HttpPort.HasValue && (patch.HttpPort.Value < 1024 || patch.HttpPort.Value > 65535))
                return Results.BadRequest(new { ok = false, message = "HTTP port must be between 1024 and 65535." });
            if (patch.DiscoveryPort.HasValue && (patch.DiscoveryPort.Value < 1024 || patch.DiscoveryPort.Value > 65535))
                return Results.BadRequest(new { ok = false, message = "Discovery port must be between 1024 and 65535." });

            var nextMode = !string.IsNullOrWhiteSpace(patch.SecurityMode)
                ? patch.SecurityMode.Trim().ToLowerInvariant()
                : current.SecurityMode;
            if (nextMode is not ("none" or "pin" or "users"))
                return Results.BadRequest(new { ok = false, message = "Security mode must be 'none', 'pin', or 'users'." });

            if (nextMode == "pin" && string.IsNullOrEmpty(patch.NewPin) && string.IsNullOrEmpty(current.PinHash))
                return Results.BadRequest(new { ok = false, message = "A PIN or password is required when enabling Shared PIN mode." });

            List<UserCredential>? preparedUsers = null;
            if (patch.Users != null)
            {
                preparedUsers = new List<UserCredential>();
                foreach (var u in patch.Users)
                {
                    if (string.IsNullOrWhiteSpace(u.Username)) continue;
                    var existing = current.Users.FirstOrDefault(e => string.Equals(e.Username, u.Username.Trim(), StringComparison.OrdinalIgnoreCase));
                    string hash = !string.IsNullOrEmpty(u.Password)
                        ? AuthService.HashSecret(u.Password)
                        : existing?.PasswordHash ?? string.Empty;
                    if (!string.IsNullOrEmpty(hash))
                        preparedUsers.Add(new UserCredential { Username = u.Username.Trim(), PasswordHash = hash });
                }
            }

            var resultingUserCount = preparedUsers?.Count ?? current.Users.Count;
            if (nextMode == "users" && resultingUserCount == 0)
                return Results.BadRequest(new { ok = false, message = "At least one user account with a password is required when enabling Users mode." });

            bool needRestart = false;
            bool shouldRevoke = false;
            config.Update(cfg =>
            {
                if (!string.IsNullOrWhiteSpace(patch.ServerName)) cfg.ServerName = patch.ServerName.Trim();
                if (patch.HttpPort.HasValue && patch.HttpPort.Value != cfg.HttpPort)
                {
                    cfg.HttpPort = patch.HttpPort.Value;
                    needRestart = true;
                }
                if (patch.DiscoveryPort.HasValue && patch.DiscoveryPort.Value != cfg.DiscoveryPort)
                {
                    cfg.DiscoveryPort = patch.DiscoveryPort.Value;
                    needRestart = true;
                }
                if (patch.EnableDiscovery.HasValue && patch.EnableDiscovery.Value != cfg.EnableDiscovery)
                {
                    cfg.EnableDiscovery = patch.EnableDiscovery.Value;
                    needRestart = true;
                }
                if (patch.AutoStart.HasValue) cfg.AutoStart = patch.AutoStart.Value;
                if (patch.StartMinimized.HasValue) cfg.StartMinimized = patch.StartMinimized.Value;
                if (patch.EnableHttps.HasValue && patch.EnableHttps.Value != cfg.EnableHttps)
                {
                    cfg.EnableHttps = patch.EnableHttps.Value;
                    needRestart = true;
                }
                if (patch.TouchpadSensitivity.HasValue) cfg.TouchpadSensitivity = patch.TouchpadSensitivity.Value;
                if (patch.ScrollSensitivity.HasValue) cfg.ScrollSensitivity = patch.ScrollSensitivity.Value;
                if (patch.InvertScroll.HasValue) cfg.InvertScroll = patch.InvertScroll.Value;
                if (patch.DisabledRemotes != null) cfg.DisabledRemotes = patch.DisabledRemotes;
                if (patch.PinnedApps != null) cfg.PinnedApps = patch.PinnedApps;
                if (!string.IsNullOrWhiteSpace(patch.SecurityMode) && !string.Equals(nextMode, cfg.SecurityMode, StringComparison.Ordinal))
                {
                    cfg.SecurityMode = nextMode;
                    shouldRevoke = true;
                }
                if (!string.IsNullOrEmpty(patch.NewPin))
                {
                    cfg.PinHash = AuthService.HashSecret(patch.NewPin);
                    shouldRevoke = true;
                }
                if (preparedUsers != null && !UsersMatch(cfg.Users, preparedUsers))
                {
                    cfg.Users = preparedUsers;
                    shouldRevoke = true;
                }
            });

            if (shouldRevoke)
                auth.RevokeAll();

            log.Info("Config", "Configuration updated via Web Manager.");
            notifyStateChanged();
            if (needRestart) _ = Task.Run(host.RestartAsync);
            return Results.Json(new { ok = true, restarting = needRestart }, WebJson.Options);
        });

        app.MapGet("/api/system/logs", (HttpContext ctx, int? limit, string? level, string? filter) =>
        {
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            var minLvl = Enum.TryParse<Core.Logging.LogLevel>(level, true, out var parsed)
                ? parsed
                : Core.Logging.LogLevel.Info;
            return Results.Json(new { entries = log.Query(limit ?? 100, minLvl, filter) }, WebJson.Options);
        });

        app.MapGet("/api/system/remotes", (HttpContext ctx) =>
        {
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            var remotes = registry.GetAll().Select(r => new
            {
                r.Id,
                r.Name,
                r.Category,
                r.Description,
                r.Icon,
                r.IsBuiltIn,
                r.Enabled,
                r.Controls,
                hasShellActions = !r.IsBuiltIn && r.Controls.Any(c =>
                    c.Params != null &&
                    c.Params.TryGetValue("kind", out var k) &&
                    k?.ToString() is "cmd" or "powershell")
            });
            return Results.Json(new { ok = true, remotes }, WebJson.Options);
        });

        app.MapPost("/api/system/remotes/reload", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            registry.Reload();
            return Results.Json(new { ok = true, count = registry.GetAll().Count }, WebJson.Options);
        });

        app.MapPost("/api/system/remotes/custom", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            var req = await WebSecurity.ReadJsonBodyAsync<SaveCustomRemoteRequest>(ctx).ConfigureAwait(false);
            if (req == null || string.IsNullOrWhiteSpace(req.Json))
                return Results.BadRequest(new { ok = false, message = "Missing JSON." });
            try
            {
                var path = registry.SaveCustomRemote(req.FileName ?? "custom.json", req.Json);
                return Results.Json(new { ok = true, path }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, message = ex.Message });
            }
        });

        app.MapDelete("/api/system/remotes/custom/{id}", (HttpContext ctx, string id) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            var removed = registry.DeleteCustomRemote(id);
            return removed
                ? Results.Json(new { ok = true }, WebJson.Options)
                : Results.NotFound(new { ok = false, message = "Custom remote not found." });
        });

        app.MapPost("/api/system/restart", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var (allowed, code) = WebSecurity.CheckManagerAccess(ctx, auth, config.Current);
            if (!allowed) return WebSecurity.ManagerDeniedResult(code);
            _ = Task.Run(async () =>
            {
                await Task.Delay(250).ConfigureAwait(false);
                await host.RestartAsync().ConfigureAwait(false);
            });
            return Results.Json(new { ok = true }, WebJson.Options);
        });
    }

    private static bool UsersMatch(List<UserCredential> a, List<UserCredential> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Username, b[i].Username, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a[i].PasswordHash, b[i].PasswordHash, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
