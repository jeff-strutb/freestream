using System.Text;
using System.Xml.Linq;

namespace GpuPvmManager.Core.Deploy;

/// <param name="ComputerName">Guest computer name; sanitized to a valid NetBIOS name.</param>
/// <param name="UiLanguage">Image default language, e.g. en-US.</param>
/// <param name="Locale">Host culture for system/user locale and input, e.g. en-US.</param>
/// <param name="ProductKey">For editions that ask for one during setup, such as LTSC; null for the rest.</param>
public sealed record UnattendOptions(
    string AdminName,
    string AdminPassword,
    string ComputerName,
    string UiLanguage,
    string Locale,
    string? ProductKey = null);

/// <summary>
/// Builds Panther\unattend.xml for automatic deploy: creates the local administrator, skips OOBE network
/// and privacy pages, and sets PreventDeviceEncryption = 1 in the specialize pass so Windows 11 automatic
/// device encryption on a vTPM VM never locks the volume (which would break offline driver sync).
/// The password exists only in this file; SetupComplete.cmd deletes it.
/// </summary>
public static class UnattendBuilder
{
    private static readonly XNamespace U = "urn:schemas-microsoft-com:unattend";
    private static readonly XNamespace Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    public const string PreventDeviceEncryptionCommand =
        @"reg add HKLM\SYSTEM\CurrentControlSet\Control\BitLocker /v PreventDeviceEncryption /t REG_DWORD /d 1 /f";

    public const string BypassNroCommand =
        @"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f";

    /// <summary>Deletes the unattend file (and its cached copies) and then itself.</summary>
    public const string SetupCompleteCmd =
        "@echo off\r\n" +
        "del /f /q \"%WINDIR%\\Panther\\unattend.xml\" >nul 2>&1\r\n" +
        "del /f /q \"%WINDIR%\\Panther\\unattend-original.xml\" >nul 2>&1\r\n" +
        "del /f /q \"%WINDIR%\\System32\\Sysprep\\unattend.xml\" >nul 2>&1\r\n" +
        "del /f /q \"%~f0\"\r\n";

    /// <summary>
    /// SetupComplete.cmd, setting a static address first when there is one. It finds the network adapter itself
    /// rather than relying on its name, and the values come from <see cref="StaticIp.Parse"/>, so they're plain IPv4.
    /// </summary>
    public static string SetupComplete(StaticIp? ip)
    {
        if (ip is null) return SetupCompleteCmd;
        var dns = string.Join(',', ip.Dns.Select(d => $"'{d}'"));
        var script = "$n = Get-NetAdapter -Physical | Select-Object -First 1; "
                     + "Set-NetIPInterface -InterfaceIndex $n.ifIndex -AddressFamily IPv4 -Dhcp Disabled; "
                     + $"New-NetIPAddress -InterfaceIndex $n.ifIndex -IPAddress '{ip.Address}' -PrefixLength {ip.PrefixLength} -DefaultGateway '{ip.Gateway}'; "
                     + $"Set-DnsClientServerAddress -InterfaceIndex $n.ifIndex -ServerAddresses {dns}";
        var line = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"{script}\" >nul 2>&1\r\n";
        return SetupCompleteCmd.Replace("@echo off\r\n", "@echo off\r\n" + line);
    }

    public static string Build(UnattendOptions o)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(o.AdminName);
        ArgumentNullException.ThrowIfNull(o.AdminPassword);

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(U + "unattend",
                new XAttribute(XNamespace.Xmlns + "wcm", Wcm),
                new XElement(U + "settings", new XAttribute("pass", "specialize"),
                    Component("Microsoft-Windows-Deployment",
                        new XElement(U + "RunSynchronous",
                            RunSync(1, PreventDeviceEncryptionCommand),
                            RunSync(2, BypassNroCommand))),
                    Component("Microsoft-Windows-Shell-Setup",
                        new XElement(U + "ComputerName", SanitizeComputerName(o.ComputerName)),
                        // Microsoft allows it only in this pass.
                        o.ProductKey is null ? null : new XElement(U + "ProductKey", o.ProductKey))),
                new XElement(U + "settings", new XAttribute("pass", "oobeSystem"),
                    Component("Microsoft-Windows-International-Core",
                        new XElement(U + "InputLocale", o.Locale),
                        new XElement(U + "SystemLocale", o.Locale),
                        new XElement(U + "UILanguage", o.UiLanguage),
                        new XElement(U + "UserLocale", o.Locale)),
                    Component("Microsoft-Windows-Shell-Setup",
                        new XElement(U + "OOBE",
                            new XElement(U + "HideEULAPage", "true"),
                            new XElement(U + "HideOEMRegistrationScreen", "true"),
                            new XElement(U + "HideOnlineAccountScreens", "true"),
                            new XElement(U + "HideWirelessSetupInOOBE", "true"),
                            new XElement(U + "HideLocalAccountScreen", "true"),
                            new XElement(U + "ProtectYourPC", "3")),
                        new XElement(U + "UserAccounts",
                            new XElement(U + "LocalAccounts",
                                new XElement(U + "LocalAccount", new XAttribute(Wcm + "action", "add"),
                                    new XElement(U + "Password",
                                        new XElement(U + "Value", EncodePassword(o.AdminPassword, "Password")),
                                        new XElement(U + "PlainText", "false")),
                                    new XElement(U + "DisplayName", o.AdminName),
                                    new XElement(U + "Group", "Administrators"),
                                    new XElement(U + "Name", o.AdminName))))))));

        var sb = new StringBuilder();
        using (var w = new Utf8StringWriter(sb)) doc.Save(w);
        return sb.ToString();
    }

    /// <summary>Unattend password obfuscation: Base64(UTF-16LE(password + element name)).</summary>
    public static string EncodePassword(string password, string elementName) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(password + elementName));

    /// <summary>
    /// A product key in the form Windows takes (five groups of five), in capitals; null if it isn't one. Only the form can be
    /// checked here, and an invalid key in the answer file stops Windows Setup.
    /// </summary>
    public static string? NormalizeProductKey(string key)
    {
        var k = key.Trim().ToUpperInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(k, "^[A-Z0-9]{5}(-[A-Z0-9]{5}){4}$") ? k : null;
    }

    /// <summary>NetBIOS-safe: letters, digits and hyphens, at most 15 characters, not all digits.</summary>
    public static string SanitizeComputerName(string name)
    {
        var chars = name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(15).ToArray();
        var s = new string(chars).Trim('-');
        if (s.Length == 0 || s.All(char.IsAsciiDigit)) s = "GPUVM" + s;
        return s.Length > 15 ? s[..15] : s;
    }

    private static XElement Component(string name, params object?[] content) =>
        new(U + "component",
            new XAttribute("name", name),
            new XAttribute("processorArchitecture", "amd64"),
            new XAttribute("publicKeyToken", "31bf3856ad364e35"),
            new XAttribute("language", "neutral"),
            new XAttribute("versionScope", "nonSxS"),
            content);

    private static XElement RunSync(int order, string path) =>
        new(U + "RunSynchronousCommand", new XAttribute(Wcm + "action", "add"),
            new XElement(U + "Order", order),
            new XElement(U + "Path", path));

    private sealed class Utf8StringWriter(StringBuilder sb) : StringWriter(sb)
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }
}
