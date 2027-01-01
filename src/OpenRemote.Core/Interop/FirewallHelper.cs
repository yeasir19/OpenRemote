using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenRemote.Core.Interop;

public sealed record FirewallStatus(bool RulePresent, string RuleName, string Detail);

/// <summary>
/// Checks and configures inbound Windows Defender Firewall rules safely without cmd.exe shell interpolation.
/// </summary>
public static class FirewallHelper
{
    public const string TcpRuleName = "OpenRemote TCP";
    public const string UdpRuleName = "OpenRemote Discovery UDP";

    public static FirewallStatus CheckStatus(int httpPort)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("advfirewall");
            psi.ArgumentList.Add("firewall");
            psi.ArgumentList.Add("show");
            psi.ArgumentList.Add("rule");
            psi.ArgumentList.Add($"name={TcpRuleName}");

            using var p = Process.Start(psi);
            if (p == null) return new FirewallStatus(false, TcpRuleName, "Could not launch netsh.");
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            bool found = p.ExitCode == 0 && Regex.IsMatch(output, $@"\b{httpPort}\b");
            return found
                ? new FirewallStatus(true, TcpRuleName, $"Inbound TCP port {httpPort} allowed (Private/Domain).")
                : new FirewallStatus(false, TcpRuleName, $"Rule missing for TCP {httpPort}. Click 'Allow in Firewall' (set your network profile to Private if devices still cannot connect).");
        }
        catch (Exception ex)
        {
            return new FirewallStatus(false, TcpRuleName, ex.Message);
        }
    }

    public static bool EnsureRulesElevated(int httpPort, int discoveryPort, string exePath)
    {
        if (httpPort is < 1024 or > 65535 || discoveryPort is < 1024 or > 65535)
            return false;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        try
        {
            static string PsLit(string s) => "'" + s.Replace("'", "''") + "'";

            var script = $"""
                $ErrorActionPreference = 'Stop'
                $tcpName = {PsLit(TcpRuleName)}
                $udpName = {PsLit(UdpRuleName)}
                $exe = {PsLit(exePath)}
                Get-NetFirewallRule -DisplayName $tcpName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
                Get-NetFirewallRule -DisplayName $udpName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
                New-NetFirewallRule -DisplayName $tcpName -Direction Inbound -Action Allow -Protocol TCP -LocalPort {httpPort} -Profile Private,Domain -Program $exe | Out-Null
                New-NetFirewallRule -DisplayName $udpName -Direction Inbound -Action Allow -Protocol UDP -LocalPort {discoveryPort} -Profile Private,Domain -Program $exe | Out-Null
                """;

            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(20000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
