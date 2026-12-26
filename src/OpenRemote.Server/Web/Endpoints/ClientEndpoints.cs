using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;

namespace OpenRemote.Server.Web.Endpoints;

internal static class ClientEndpoints
{
    public static void Map(
        WebApplication app,
        ConfigStore config,
        AuthService auth,
        RemoteRegistry registry,
        ActionRouter router,
        AudioController audio,
        SystemMonitor monitor,
        LogRingBuffer log,
        Func<string, string> getCachedQrSvg,
        Action notifyStateChanged)
    {
        app.MapGet("/api/auth/info", (HttpContext ctx) =>
        {
            var cfg = config.Current;
            var token = WebSecurity.ExtractToken(ctx);
            var session = auth.TryGetSessionByToken(cfg, token);
            var primary = NetworkHelper.GetLanAddresses().FirstOrDefault();
            return Results.Json(new
            {
                serverName = cfg.ServerName,
                version = AppInfo.Version,
                httpsEnabled = cfg.EnableHttps,
                primaryMac = primary?.MacAddress ?? "",
                securityMode = cfg.SecurityMode,
                authRequired = auth.RequiresAuth(cfg),
                authenticated = session != null || !auth.RequiresAuth(cfg),
                deviceId = session?.DeviceId,
                deviceLabel = session?.DeviceLabel,
                username = session?.Username
            }, WebJson.Options);
        });

        app.MapGet("/api/pairing", () =>
        {
            var cfg = config.Current;
            var ips = NetworkHelper.GetLanAddresses();
            var primary = ips.FirstOrDefault();
            var primaryIp = primary?.IpAddress ?? "127.0.0.1";
            var scheme = cfg.EnableHttps ? "https" : "http";
            var clientUrl = $"{scheme}://{primaryIp}:{cfg.HttpPort}/client/";
            var deepLink = $"openremote://connect?host={Uri.EscapeDataString(primaryIp)}&port={cfg.HttpPort}&disc={cfg.DiscoveryPort}&name={Uri.EscapeDataString(cfg.ServerName)}";
            return Results.Json(new
            {
                product = "OpenRemote",
                version = AppInfo.Version,
                serverName = cfg.ServerName,
                httpPort = cfg.HttpPort,
                discoveryPort = cfg.DiscoveryPort,
                enableDiscovery = cfg.EnableDiscovery,
                httpsEnabled = cfg.EnableHttps,
                securityMode = cfg.SecurityMode,
                authRequired = auth.RequiresAuth(cfg),
                primaryIp,
                primaryMac = primary?.MacAddress ?? "",
                clientUrl,
                pwaManifestUrl = $"{scheme}://{primaryIp}:{cfg.HttpPort}/client/manifest.webmanifest",
                wsPath = "/ws",
                deepLink,
                addresses = ips,
                qrSvg = getCachedQrSvg(clientUrl)
            }, WebJson.Options);
        });

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var body = await WebSecurity.ReadJsonBodyAsync<LoginRequest>(ctx).ConfigureAwait(false);
            var clientIp = AuthService.NormalizeIp(ctx.Connection.RemoteIpAddress?.ToString());
            var deviceLabel = !string.IsNullOrWhiteSpace(body?.DeviceLabel)
                ? body.DeviceLabel.Trim()
                : WebSocketHandler.ParseDeviceLabel(ctx.Request.Headers.UserAgent.ToString());
            bool remember = body?.RememberDevice ?? true;

            var (session, rateLimited, retryAfter) = auth.TryAuthenticateWithRateLimit(
                config.Current,
                clientIp,
                body?.Username,
                body?.Secret,
                deviceLabel,
                remember);

            if (rateLimited)
            {
                log.Warn("Auth", $"Rate-limited login from {clientIp} ({retryAfter}s)");
                ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
                return Results.Json(
                    new { ok = false, message = $"Too many failed login attempts. Try again in {retryAfter}s.", retryAfterSeconds = retryAfter },
                    WebJson.Options,
                    statusCode: 429);
            }

            if (session == null)
            {
                log.Warn("Auth", $"Failed login attempt from {clientIp}");
                return Results.Json(new { ok = false, message = "Invalid credentials." }, WebJson.Options, statusCode: 401);
            }

            WebSecurity.SetSessionCookie(ctx, session.Token, session.ExpiresAt);
            log.Info("Auth", $"Authenticated '{session.Username}' ({session.DeviceLabel}) from {clientIp}");
            notifyStateChanged();
            return Results.Json(new
            {
                ok = true,
                token = session.Token,
                deviceId = session.DeviceId,
                deviceLabel = session.DeviceLabel,
                username = session.Username,
                expiresAt = session.ExpiresAt
            }, WebJson.Options);
        });

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            var token = WebSecurity.ExtractToken(ctx);
            auth.RevokeToken(token);
            WebSecurity.ClearSessionCookie(ctx);
            notifyStateChanged();
            return Results.Json(new { ok = true }, WebJson.Options);
        });

        app.MapGet("/api/remotes", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            return Results.Json(new
            {
                serverName = config.Current.ServerName,
                remotes = registry.GetAll(),
                audio = audio.GetState(),
                nowPlaying = router.Execute(new ActionRequest("openremote.media", "media.nowplaying")).Data,
                pinnedApps = config.Current.PinnedApps
            }, WebJson.Options);
        });

        app.MapPost("/api/action", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var req = await WebSecurity.ReadJsonBodyAsync<ActionRequest>(ctx).ConfigureAwait(false);
            if (req == null) return Results.BadRequest(new { ok = false, message = "Invalid JSON payload." });
            return Results.Json(router.Execute(req), WebJson.Options);
        });

        app.MapGet("/api/monitor", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            return Results.Json(new
            {
                telemetry = monitor.Sample(),
                audio = audio.GetState(),
                nowPlaying = router.Execute(new ActionRequest("openremote.media", "media.nowplaying")).Data,
                windows = router.Execute(new ActionRequest("openremote.windows", "windows.list")).Data
            }, WebJson.Options);
        });

        app.MapPost("/api/wol", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var body = await WebSecurity.ReadJsonBodyAsync<WolRequest>(ctx).ConfigureAwait(false);
            var mac = !string.IsNullOrWhiteSpace(body?.Mac)
                ? body!.Mac
                : NetworkHelper.GetLanAddresses().FirstOrDefault()?.MacAddress ?? string.Empty;
            if (string.IsNullOrWhiteSpace(mac))
                return Results.BadRequest(new { ok = false, message = "MAC address is required." });
            try
            {
                WakeOnLan.Send(mac);
                log.Info("WoL", $"Sent Wake-on-LAN packet to {mac}");
                return Results.Json(new { ok = true, mac }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, message = ex.Message });
            }
        });

        app.MapGet("/api/monitors", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var res = router.Execute(new ActionRequest("openremote.power", "power.monitors"));
            return Results.Json(new { ok = res.Ok, monitors = res.Data }, WebJson.Options);
        });

        app.MapGet("/api/apps/installed", (HttpContext ctx, bool? refresh) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var res = router.Execute(new ActionRequest("openremote.launcher", "launcher.installed",
                new() { ["refresh"] = refresh == true ? "true" : "false" }));
            return Results.Json(new { ok = res.Ok, apps = res.Data }, WebJson.Options);
        });

        app.MapGet("/api/apps/running", (HttpContext ctx) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var res = router.Execute(new ActionRequest("openremote.monitor", "apps.running"));
            return Results.Json(new { ok = res.Ok, apps = res.Data }, WebJson.Options);
        });

        app.MapGet("/api/screen.jpg", (HttpContext ctx, int? monitor, int? w, int? q) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var p = new Dictionary<string, object?>
            {
                ["monitor"] = monitor ?? 0,
                ["maxWidth"] = w.HasValue ? Math.Clamp(w.Value, 640, 3840) : 1920,
                ["quality"] = q.HasValue ? Math.Clamp(q.Value, 40, 95) : 85
            };
            var res = router.Execute(new ActionRequest("openremote.power", "power.screenshot", p));
            if (!res.Ok || res.Data == null) return Results.Problem("Failed to capture screen.");
            var json = JsonSerializer.SerializeToElement(res.Data, WebJson.Options);
            var bytes = Convert.FromBase64String(json.GetProperty("base64").GetString()!);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(bytes, "image/jpeg");
        });

        // Continuous low-overhead MJPEG stream for near-realtime Live Screen Preview
        app.MapGet("/api/screen.mjpg", async (HttpContext ctx, int? monitor, int? w, int? q) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current))
            {
                ctx.Response.StatusCode = 401;
                return;
            }

            const string boundary = "openremoteframe";
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Connection = "keep-alive";

            int mon = monitor ?? 0;
            int maxW = w.HasValue ? Math.Clamp(w.Value, 640, 3840) : 1280;
            int qual = q.HasValue ? Math.Clamp(q.Value, 40, 95) : 70;
            var ct = ctx.RequestAborted;
            var p = new Dictionary<string, object?> { ["monitor"] = mon, ["maxWidth"] = maxW, ["quality"] = qual };

            while (!ct.IsCancellationRequested)
            {
                var res = router.Execute(new ActionRequest("openremote.power", "power.screenshot", p));
                if (!res.Ok || res.Data == null)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                var json = JsonSerializer.SerializeToElement(res.Data, WebJson.Options);
                var frameBytes = Convert.FromBase64String(json.GetProperty("base64").GetString()!);
                var header = Encoding.ASCII.GetBytes(
                    $"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {frameBytes.Length}\r\n\r\n");
                try
                {
                    await ctx.Response.Body.WriteAsync(header, ct).ConfigureAwait(false);
                    await ctx.Response.Body.WriteAsync(frameBytes, ct).ConfigureAwait(false);
                    await ctx.Response.Body.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                await Task.Delay(maxW > 1400 ? 70 : 35, ct).ConfigureAwait(false);
            }
        });

        app.MapGet("/api/fs/list", (HttpContext ctx, string? path, string? sort, string? q) =>
        {
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            try
            {
                var shortcuts = GetQuickFolders();
                if (string.IsNullOrWhiteSpace(path))
                {
                    var drives = DriveInfo.GetDrives()
                        .Where(d => d.IsReady)
                        .Select(d => new
                        {
                            name = d.Name,
                            fullPath = d.RootDirectory.FullName,
                            isDir = true,
                            size = d.TotalSize,
                            freeSpace = d.AvailableFreeSpace,
                            lastModified = (string?)null
                        })
                        .ToList();
                    return Results.Json(new { ok = true, current = "", parent = "", shortcuts, entries = drives }, WebJson.Options);
                }

                var dir = new DirectoryInfo(Path.GetFullPath(path));
                if (!dir.Exists) return Results.NotFound(new { ok = false, message = "Directory not found." });

                var enumOpts = new EnumerationOptions { IgnoreInaccessible = true };
                var term = q?.Trim();
                bool hasTerm = !string.IsNullOrEmpty(term);

                var dirs = dir.EnumerateDirectories("*", enumOpts)
                    .Where(x => !hasTerm || x.Name.Contains(term!, StringComparison.OrdinalIgnoreCase))
                    .Take(250)
                    .Select(d => new
                    {
                        name = d.Name,
                        fullPath = d.FullName,
                        isDir = true,
                        size = 0L,
                        lastModified = d.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        sortDate = d.LastWriteTimeUtc
                    });

                var files = dir.EnumerateFiles("*", enumOpts)
                    .Where(x => !hasTerm || x.Name.Contains(term!, StringComparison.OrdinalIgnoreCase))
                    .Take(250)
                    .Select(f => new
                    {
                        name = f.Name,
                        fullPath = f.FullName,
                        isDir = false,
                        size = f.Length,
                        lastModified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        sortDate = f.LastWriteTimeUtc
                    });

                var sortMode = sort?.Trim().ToLowerInvariant() ?? "name";
                IEnumerable<object> sorted = sortMode switch
                {
                    "size" => dirs.OrderBy(x => x.name, StringComparer.OrdinalIgnoreCase)
                        .Concat(files.OrderByDescending(x => x.size).ThenBy(x => x.name, StringComparer.OrdinalIgnoreCase))
                        .Select(x => (object)new { x.name, x.fullPath, x.isDir, x.size, x.lastModified }),
                    "date" => dirs.OrderByDescending(x => x.sortDate)
                        .Concat(files.OrderByDescending(x => x.sortDate))
                        .Select(x => (object)new { x.name, x.fullPath, x.isDir, x.size, x.lastModified }),
                    _ => dirs.OrderBy(x => x.name, StringComparer.OrdinalIgnoreCase)
                        .Concat(files.OrderBy(x => x.name, StringComparer.OrdinalIgnoreCase))
                        .Select(x => (object)new { x.name, x.fullPath, x.isDir, x.size, x.lastModified })
                };

                return Results.Json(new
                {
                    ok = true,
                    current = dir.FullName,
                    parent = dir.Parent?.FullName ?? string.Empty,
                    shortcuts,
                    entries = sorted.ToList()
                }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, message = ex.Message }, WebJson.Options, statusCode: 400);
            }
        });

        app.MapPost("/api/fs/mkdir", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var body = await WebSecurity.ReadJsonBodyAsync<FsMkdirRequest>(ctx).ConfigureAwait(false);
            if (body == null || string.IsNullOrWhiteSpace(body.ParentPath) || string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new { ok = false, message = "Folder path and name are required." });

            var name = body.Name.Trim();
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
                return Results.BadRequest(new { ok = false, message = "Invalid folder name." });

            try
            {
                var parent = Path.GetFullPath(body.ParentPath);
                if (!Directory.Exists(parent)) return Results.NotFound(new { ok = false, message = "Parent folder not found." });
                var target = Path.Combine(parent, name);
                if (Directory.Exists(target) || File.Exists(target))
                    return Results.BadRequest(new { ok = false, message = "An item with that name already exists." });
                Directory.CreateDirectory(target);
                return Results.Json(new { ok = true, fullPath = target }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, message = ex.Message }, WebJson.Options, statusCode: 400);
            }
        });

        app.MapPost("/api/fs/rename", async (HttpContext ctx) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            var body = await WebSecurity.ReadJsonBodyAsync<FsRenameRequest>(ctx).ConfigureAwait(false);
            if (body == null || string.IsNullOrWhiteSpace(body.Path) || string.IsNullOrWhiteSpace(body.NewName))
                return Results.BadRequest(new { ok = false, message = "Path and new name are required." });

            var newName = body.NewName.Trim();
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName is "." or "..")
                return Results.BadRequest(new { ok = false, message = "Invalid name." });

            try
            {
                var full = Path.GetFullPath(body.Path);
                var root = Path.GetPathRoot(full);
                if (string.Equals(full.TrimEnd('\\'), root?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { ok = false, message = "Cannot rename a drive root." });

                var parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent))
                    return Results.BadRequest(new { ok = false, message = "Invalid path." });

                var dest = Path.Combine(parent, newName);
                if (Directory.Exists(full))
                    Directory.Move(full, dest);
                else if (File.Exists(full))
                    File.Move(full, dest);
                else
                    return Results.NotFound(new { ok = false, message = "Item not found." });

                return Results.Json(new { ok = true, fullPath = dest }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, message = ex.Message }, WebJson.Options, statusCode: 400);
            }
        });

        app.MapDelete("/api/fs/item", (HttpContext ctx, string? path) =>
        {
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx)) return WebSecurity.OriginForbiddenResult();
            if (!WebSecurity.IsClientAuthorized(ctx, auth, config.Current)) return WebSecurity.UnauthorizedResult();
            if (string.IsNullOrWhiteSpace(path))
                return Results.BadRequest(new { ok = false, message = "Path is required." });

            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full);
                if (string.Equals(full.TrimEnd('\\'), root?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { ok = false, message = "Cannot delete a drive root." });

                if (Directory.Exists(full))
                    Directory.Delete(full, recursive: true);
                else if (File.Exists(full))
                    File.Delete(full);
                else
                    return Results.NotFound(new { ok = false, message = "Item not found." });

                return Results.Json(new { ok = true }, WebJson.Options);
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, message = ex.Message }, WebJson.Options, statusCode: 400);
            }
        });
    }

    private sealed record FsMkdirRequest(string? ParentPath, string? Name);
    private sealed record FsRenameRequest(string? Path, string? NewName);
    private sealed record WolRequest(string? Mac);

    private static List<object> GetQuickFolders()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new (string Name, string Path)[]
        {
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("Downloads", Path.Combine(userProfile, "Downloads")),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic))
        };
        return candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Path) && Directory.Exists(c.Path))
            .Select(c => (object)new { name = c.Name, fullPath = c.Path })
            .ToList();
    }
}
