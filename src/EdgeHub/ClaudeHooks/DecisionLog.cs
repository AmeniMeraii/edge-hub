using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace EdgeHub.ClaudeHooks;

/// <summary>
/// <c>decisions.log</c>: one line for each decision taken on the tablet (PLAN 4.7), with the time, the session, the
/// folder, the tool and the command, the file, or the tool's input. A request the tablet did not decide leaves no line;
/// a decision Claude Code no longer waited for says so. No folder: no log. Writing never fails the decision.
/// </summary>
public sealed partial class DecisionLog(string? folder, TimeProvider time, ILogger? logger = null)
{
    public const string FileName = "decisions.log";

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly Lock _gate = new();

    public void Record(PermissionCard card, Verdict verdict, bool delivered = true)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{time.GetLocalNow():yyyy-MM-dd HH:mm:ss zzz} · {Said(verdict)}{(delivered ? "" : " (Claude Code n'attendait plus)")} · session {OneLine(card.Session)} · dossier {OneLine(card.Folder ?? "?")} · {OneLine(card.Tool)} · {OneLine(card.Summary)}\n");
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, FileName), line, Utf8);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The decision still goes to Claude Code. The line is not logged: it holds the command.
            LogNotWritten(_logger, e.GetType().Name);
        }
    }

    private static string Said(Verdict verdict) => verdict switch
    {
        Verdict.Allow => "autorisé depuis la tablette",
        Verdict.Deny => "refusé depuis la tablette",
        _ => "renvoyé au PC depuis la tablette",
    };

    /// <summary>
    /// A command of several lines stays on one line of the log, and any other control or format character is written as
    /// its code: an escape sequence must not rewrite earlier lines when the log is shown in a terminal.
    /// </summary>
    private static string OneLine(string text)
    {
        var line = new StringBuilder(text.Length);
        foreach (char c in text.ReplaceLineEndings(" ⏎ ").Replace('\t', ' '))
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                line.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                line.Append(c);
            }
        }

        return line.ToString();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Écriture impossible dans decisions.log ({Error})")]
    private static partial void LogNotWritten(ILogger logger, string error);
}
