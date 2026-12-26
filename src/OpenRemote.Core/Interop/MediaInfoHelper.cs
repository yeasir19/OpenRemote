using OpenRemote.Core.Interop;

namespace OpenRemote.Core.Interop;

public sealed record NowPlayingInfo(string Title, string AppName, bool Active);

/// <summary>
/// Lightweight Now-Playing detector using visible desktop media player/browser window titles (zero WinRT/NuGet deps).
/// </summary>
public sealed class MediaInfoHelper
{
    private readonly WindowController _windows;

    private static readonly (string ProcessName, string Label, string[] Suffixes)[] Players =
    {
        ("Spotify", "Spotify", new[] { " - Spotify" }),
        ("vlc", "VLC", new[] { " - VLC media player" }),
        ("PotPlayerMini64", "PotPlayer", new[] { " - PotPlayer" }),
        ("PotPlayerMini", "PotPlayer", new[] { " - PotPlayer" }),
        ("mpv", "mpv", new[] { " - mpv" }),
        ("MusicBee", "MusicBee", new[] { " - MusicBee" }),
        ("foobar2000", "foobar2000", new[] { " - foobar2000" }),
        ("AppleMusic", "Apple Music", new[] { " - Apple Music" }),
        ("chrome", "Chrome", new[] { " - Google Chrome" }),
        ("msedge", "Edge", new[] { " - Personal - Microsoft​ Edge", " - Microsoft​ Edge", " - Microsoft Edge" }),
        ("firefox", "Firefox", new[] { " — Mozilla Firefox", " - Mozilla Firefox" }),
        ("brave", "Brave", new[] { " - Brave" })
    };

    public MediaInfoHelper(WindowController windows)
    {
        _windows = windows;
    }

    public NowPlayingInfo GetNowPlaying()
    {
        var wins = _windows.ListWindows();
        // Prefer dedicated media players first, then browsers showing YouTube/Spotify/Netflix/SoundCloud
        foreach (var w in wins)
        {
            var match = Players.FirstOrDefault(p =>
                string.Equals(p.ProcessName, w.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(match.ProcessName)) continue;

            var title = w.Title.Trim();
            foreach (var suf in match.Suffixes)
            {
                if (title.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    title = title[..^suf.Length].Trim();
            }

            bool isBrowser = match.ProcessName is "chrome" or "msedge" or "firefox" or "brave";
            if (isBrowser)
            {
                bool isMediaTab =
                    title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Netflix", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("SoundCloud", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Twitch", StringComparison.OrdinalIgnoreCase);
                if (!isMediaTab) continue;
                title = title.Replace(" - YouTube", "", StringComparison.OrdinalIgnoreCase)
                             .Replace(" - Netflix", "", StringComparison.OrdinalIgnoreCase)
                             .Trim();
                return new NowPlayingInfo(title, match.Label, true);
            }

            // Skip idle dedicated player titles
            if (title.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("VLC media player", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(title))
                return new NowPlayingInfo(title, match.Label, true);
        }

        return new NowPlayingInfo("Nothing playing", "", false);
    }
}
