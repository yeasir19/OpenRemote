using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OpenRemote.Core.Interop;

/// <summary>
/// Thread-safe STA bridge for reading and writing the Windows clipboard from background threads.
/// </summary>
public sealed class ClipboardBridge
{
    public string GetText() => RunSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty) ?? string.Empty;

    public void SetText(string text) => RunSta(() =>
    {
        if (string.IsNullOrEmpty(text))
            Clipboard.Clear();
        else
            Clipboard.SetText(text);
        return true;
    });

    private static T RunSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    captured = null;
                    result = action();
                    return;
                }
                catch (ExternalException ex) when (attempt < 2)
                {
                    captured = ex;
                    Thread.Sleep(40);
                }
                catch (Exception ex)
                {
                    captured = ex;
                    return;
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(3)))
            throw new TimeoutException("Clipboard access timed out.");
        if (captured != null) throw captured;
        return result;
    }
}
