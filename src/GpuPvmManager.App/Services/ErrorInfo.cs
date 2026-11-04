using System.Text;
using GpuPvmManager.Core.Events;
using GpuPvmManager.Host.PowerShell;
using GpuPvmManager.Host.Services;
using Wpf.Ui.Controls;

namespace GpuPvmManager.App.Services;

/// <summary>
/// What an error InfoBar shows: the translated cause as the title, the fix as the message, and a Details
/// expander with the raw event text and the cmdlet error.
/// </summary>
public sealed record ErrorInfo(string Title, string Message, string Details, string? FixAction, InfoBarSeverity Severity = InfoBarSeverity.Error)
{
    public bool HasDetails => !string.IsNullOrWhiteSpace(Details);
    public bool HasFix => FixAction == "ApplyDevicePolicy";

    public static ErrorInfo From(Exception ex)
    {
        if (ex is OperationFailedException of) return From(of.Translation, of.InnerException);
        if (ex is ScriptFailedException sf)
            return new ErrorInfo(sf.Error.Message, "", Raw(null, sf), null);
        return new ErrorInfo(ex.Message, "", ex.ToString(), null);
    }

    public static ErrorInfo From(Translation t, Exception? inner)
    {
        var sb = new StringBuilder();
        if (t.SecondaryMessage is not null) sb.AppendLine(t.SecondaryMessage).AppendLine();
        foreach (var e in t.RawEvents)
            sb.AppendLine($"{e.TimeCreated.LocalDateTime:G}  {ShortLog(e.LogName)} {e.Id}  {e.Message}");
        if (inner is ScriptFailedException sf)
            sb.AppendLine().Append(Raw(null, sf));
        return new ErrorInfo(t.Cause, t.Fix, sb.ToString().Trim(), t.FixAction);
    }

    private static string Raw(string? prefix, ScriptFailedException sf) =>
        $"{prefix}{sf.Script}: {sf.Error.Message}\nCategory: {sf.Error.Category}\nFullyQualifiedErrorId: {sf.Error.FullyQualifiedErrorId}\n{sf.Error.ScriptStackTrace}\n{sf.Stderr}".Trim();

    private static string ShortLog(string log) => log.Replace("Microsoft-Windows-Hyper-V-", "").Replace("-Admin", "");
}
