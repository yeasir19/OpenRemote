using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OpenRemote.Core.Interop;

public sealed record InstalledAppInfo(string Id, string Name, string Category);

/// <summary>
/// Scans Windows Start Menu shortcuts (.lnk / .url) to provide a fast, safe list of installed apps.
/// Keeps exact file paths server-side so clients launch only by validated ID.
/// </summary>
public sealed class InstalledAppsService
{
    private static readonly string[] ExcludedTerms =
    {
        "uninstall", "remove ", "readme", "help", "manual", "documentation",
        "license", "release notes", "website", "homepage", "visit ", "change log", "changelog"
    };

    private readonly object _gate = new();
    private Dictionary<string, string> _pathById = new(StringComparer.OrdinalIgnoreCase);
    private List<InstalledAppInfo> _cachedApps = new();
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    public IReadOnlyList<InstalledAppInfo> GetApps(bool forceRefresh = false)
    {
        lock (_gate)
        {
            if (!forceRefresh && _cachedApps.Count > 0 && DateTimeOffset.UtcNow - _cachedAt < CacheTtl)
                return _cachedApps;

            ScanUnsafe();
            return _cachedApps;
        }
    }

    public string? ResolvePath(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            if (_pathById.Count == 0) ScanUnsafe();
            return _pathById.TryGetValue(id.Trim(), out var path) && File.Exists(path) ? path : null;
        }
    }

    private void ScanUnsafe()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
        };

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<InstalledAppInfo>();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.lnk", enumOpts))
                {
                    var name = Path.GetFileNameWithoutExtension(file).Trim();
                    if (string.IsNullOrWhiteSpace(name) || name.Length < 2) continue;
                    var lower = name.ToLowerInvariant();
                    if (ExcludedTerms.Any(t => lower.Contains(t, StringComparison.Ordinal))) continue;
                    if (!seenNames.Add(name)) continue;

                    var relDir = Path.GetDirectoryName(Path.GetRelativePath(root, file)) ?? string.Empty;
                    var category = string.IsNullOrWhiteSpace(relDir) || relDir == "."
                        ? "Apps"
                        : relDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                    if (category.Equals("Startup", StringComparison.OrdinalIgnoreCase)) continue;

                    var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToLowerInvariant())))[..12].ToLowerInvariant();
                    apps.Add(new InstalledAppInfo(id, name, category));
                    map[id] = file;
                }
            }
            catch
            {
                // Skip unreadable folders
            }
        }

        _cachedApps = apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Take(250).ToList();
        _pathById = map;
        _cachedAt = DateTimeOffset.UtcNow;
    }
}
