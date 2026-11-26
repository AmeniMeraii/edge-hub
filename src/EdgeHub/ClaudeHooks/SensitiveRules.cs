using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EdgeHub.ClaudeHooks;

/// <summary>A command pattern (a regular expression, case ignored) that makes a request sensitive, and why, in French.</summary>
public sealed record SensitiveRule(string Pattern, string Reason);

/// <summary>Whether the tablet may not allow a request and, when it may not, why: the card shows the reason.</summary>
public sealed record Sensitivity(bool IsSensitive, string? Reason)
{
    public static Sensitivity None { get; } = new(false, null);
}

/// <summary>
/// Tells the requests the tablet may not allow (PLAN 4.7, US-503). The command rules (push --force, reset --hard,
/// recursive deletes) can be replaced in the settings; the rest always applies: whatever touches <c>.git</c>,
/// <c>.claude</c>, <c>.vscode</c> or <c>.husky</c>, the Edge Hub service itself, the registry, whatever reaches outside
/// the project's folder (an absolute path elsewhere, <c>..</c> going up, <c>~</c>, <c>cd</c> elsewhere, a variable such
/// as <c>%USERPROFILE%</c>), a session folder too wide to be a project, an encoded command, invisible characters, and a
/// command run outside Claude Code's sandbox. In doubt, a request is sensitive: the question then goes back to the PC.
/// </summary>
public sealed partial class SensitiveRules
{
    public const string Outside = "hors du dossier du projet";
    public const string NoProject = "dossier du projet inconnu";
    public const string TooWide = "dossier de la session trop large pour être un projet";
    public const string Service = "touche au service Edge Hub";
    public const string ShortName = "chemin abrégé (nom court)";
    public const string Registry = "touche au registre";
    public const string Obscured = "commande encodée ou évaluée, illisible sur la tablette";
    public const string NoSandbox = "hors du bac à sable de Claude Code";
    public const string Hidden = "caractères invisibles";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>Folders that change how git, Claude Code or VS Code behave: writing there can run code later.</summary>
    private static readonly HashSet<string> ProtectedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".claude", ".vscode", ".husky" };

    /// <summary>Where a tool names the file it works on.</summary>
    private static readonly string[] FileFields = ["file_path", "notebook_path", "path"];

    /// <summary>Variables that name a folder outside any project, wherever they appear.</summary>
    private static readonly HashSet<string> OutsideVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "USERPROFILE", "HOME", "HOMEPATH", "HOMEDRIVE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR",
        "PROGRAMFILES", "ProgramFiles(x86)", "PROGRAMDATA", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "ONEDRIVE",
        "PUBLIC", "ALLUSERSPROFILE", "PROFILE", "PSHOME",
    };

    /// <summary>Variables that name the current folder: a path built on them stays where the command runs.</summary>
    private static readonly HashSet<string> HereVariables = new(StringComparer.OrdinalIgnoreCase) { "PWD", "CD", "PSScriptRoot" };

    // Each rule reads one command of a chain (the text between two of | ; & and line breaks), once its quotes are
    // removed, its line continuations joined and its dashes made plain: "+main", –Recurse and a \ at the end of a line
    // change nothing. Git takes any unambiguous start of a long option (--ha for --hard).
    public static IReadOnlyList<SensitiveRule> Defaults { get; } =
    [
        new(@"\bgit\b[^|;&\n]*\spush\b[^|;&\n]*\s(?:--for\S*|-[a-z]*f[a-z]*(?=\s|$)|\+\S)", "push forcé"),
        new(@"\bgit\b[^|;&\n]*\spush\b[^|;&\n]*\s(?:--mi\S*|--de\S*|-d(?=\s|$)|--pru\S*|:\S)", "push qui supprime ou écrase des branches"),
        new(@"\bgit\b[^|;&\n]*\sreset\b[^|;&\n]*\s--ha\S*", "reset --hard"),
        new(@"\bgit\b[^|;&\n]*\sclean\b[^|;&\n]*\s(?:-[a-z]*f|--f\S*)", "git clean"),
        // rm -r, -rf, -fr, --r…; Remove-Item and its aliases with -Recurse (or -r, -rec…).
        new(@"\b(?:rm|remove-item|ri|rmdir|rd|del|erase)\b[^|;&\n]*\s(?:-r|--r|-(?-i:[dfiv]+[rR]))", "suppression récursive"),
        new(@"\b(?:del|erase|rmdir|rd)\b[^|;&\n]*\s/(?:[a-z]+/)*s(?:/[a-z]+)*(?=\s|$)", "suppression récursive"),
        new(@"\b(?:gci|ls|dir|get-childitem)\b[^;&\n]*\s-r\w*[^;&\n]*\|\s*(?:rm|ri|del|erase|rd|rmdir|remove-item)\b", "suppression récursive"),
        new(@"\brobocopy\b[^|;&\n]*\s/(?:mir|purge)\b|\bfind\b[^|;&\n]*\s-delete\b|\bDirectory\]::Delete\b|\bshutil\.rmtree\b", "suppression récursive"),
    ];

    private readonly (Regex Pattern, string Reason)[] _rules;
    private readonly string? _service;
    private readonly string? _profile;

    /// <param name="rules">The command rules: <see cref="Defaults"/>, or those of the settings.</param>
    /// <param name="serviceFolder">The Edge Hub service's own folder: no request may change it from the tablet.</param>
    /// <param name="userProfile">The user's profile; by default the current user's.</param>
    public SensitiveRules(IEnumerable<SensitiveRule> rules, string? serviceFolder = null, string? userProfile = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules
            .Select(rule => (new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout), rule.Reason))
            .ToArray();
        _service = string.IsNullOrWhiteSpace(serviceFolder) ? null : ProjectPaths.Full(serviceFolder, serviceFolder);
        string profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _profile = string.IsNullOrWhiteSpace(profile) ? null : ProjectPaths.Full(profile, profile);
    }

    /// <summary>The pattern's error in French, or null when it is a valid regular expression.</summary>
    public static string? PatternError(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "le motif est vide";
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            return null;
        }
        catch (ArgumentException e)
        {
            return e.Message;
        }
    }

    /// <summary>Whether a text holds characters that do not show, or show in another order: what the tablet shows would not be what runs.</summary>
    public static bool HasHiddenCharacters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (char c in text)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(c);
            // The zero-width joiner holds emojis together; tabs and line breaks show.
            if ((category == UnicodeCategory.Format && c != '\u200D') || (category == UnicodeCategory.Control && c is not ('\t' or '\n' or '\r')))
            {
                return true;
            }
        }

        return false;
    }

    /// <param name="toolName">The tool Claude Code asks for; not needed to judge, the input says it all.</param>
    /// <param name="toolInput">The tool's input: its <c>command</c>, the file it writes, or anything else.</param>
    /// <param name="cwd">The session's folder, taken as the project's folder.</param>
    public Sensitivity Check(string? toolName, JsonElement? toolInput, string? cwd)
    {
        _ = toolName;
        var reasons = new List<string>();
        string? project = CheckProject(cwd, reasons);

        string? command = Text(toolInput, "command");
        string[] files = FileFields.Select(field => Text(toolInput, field)).OfType<string>().ToArray();
        if (command is not null)
        {
            CheckCommand(command, project, reasons);
        }

        foreach (string file in files)
        {
            if (HasHiddenCharacters(file))
            {
                reasons.Add(Hidden);
            }

            CheckPath(file, project, reasons);
        }

        if (command is null && files.Length == 0 && toolInput is { } other)
        {
            // Another tool (an MCP server's…): every text it holds that names a path is judged like a file.
            foreach (string text in Texts(other, depth: 0))
            {
                if (HasHiddenCharacters(text))
                {
                    reasons.Add(Hidden);
                }

                if (AsPath(text) is not null || text.StartsWith('~'))
                {
                    CheckPath(text, project, reasons);
                }
            }
        }

        if (toolInput is { ValueKind: JsonValueKind.Object } input
            && input.TryGetProperty("dangerouslyDisableSandbox", out JsonElement sandbox)
            && sandbox.ValueKind == JsonValueKind.True)
        {
            reasons.Add(NoSandbox);
        }

        return reasons.Count == 0 ? Sensitivity.None : new Sensitivity(true, string.Join(", ", reasons.Distinct(StringComparer.Ordinal)));
    }

    internal static string? Text(JsonElement? input, string field) =>
        input is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(field, out JsonElement found)
        && found.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(found.GetString())
            ? found.GetString()
            : null;

    /// <summary>The project's full path, or null when the session's folder cannot be one; the reason goes to the list.</summary>
    private string? CheckProject(string? cwd, List<string> reasons)
    {
        if (string.IsNullOrWhiteSpace(cwd) || ProjectPaths.Full(cwd, cwd) is not { } project)
        {
            reasons.Add(NoProject);
            return null;
        }

        string trimmed = Path.TrimEndingDirectorySeparator(project);
        bool driveRoot = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(project) ?? ""), trimmed, StringComparison.OrdinalIgnoreCase);
        if (driveRoot || (_profile is not null && ProjectPaths.IsInside(_profile, project)))
        {
            // The whole profile (or the whole drive) would count as the project: .ssh, the startup folder…
            reasons.Add(TooWide);
            return null;
        }

        CheckSegments(project, reasons);
        if (_service is not null && ProjectPaths.IsInside(project, _service))
        {
            reasons.Add(Service);
        }

        return project;
    }

    private void CheckCommand(string command, string? project, List<string> reasons)
    {
        if (HasHiddenCharacters(command))
        {
            reasons.Add(Hidden);
        }

        string plain = Plain(command);
        foreach ((Regex pattern, string reason) in _rules)
        {
            try
            {
                if (pattern.IsMatch(plain))
                {
                    reasons.Add(reason);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Too long to tell: sensitive.
                reasons.Add(reason);
            }
        }

        if (RegistryWord().IsMatch(plain))
        {
            reasons.Add(Registry);
        }

        if (ObscuredCommand().IsMatch(plain))
        {
            reasons.Add(Obscured);
        }

        foreach (Match folder in ProtectedWord().Matches(plain))
        {
            reasons.Add(InFolder(folder.Groups["name"].Value));
        }

        if (ShortNameWord().IsMatch(plain))
        {
            reasons.Add(ShortName);
        }

        if (project is null)
        {
            return;
        }

        if (NamesAFolderElsewhere(plain))
        {
            reasons.Add(Outside);
        }

        foreach (Match cd in ChangeFolder().Matches(plain))
        {
            string target = cd.Groups["target"].Value.Trim();
            if (target.Length == 0 || target == "-" || target.StartsWith('~') || target.StartsWith('/') || target.StartsWith('\\'))
            {
                // cd alone is the home folder in Bash; cd - the previous one; / and \ a drive's root.
                reasons.Add(Outside);
            }
            else
            {
                CheckPath(target, project, reasons);
            }
        }

        foreach (Match word in Words().Matches(command))
        {
            foreach (string candidate in Candidates(word.Value.Trim('"', '\'')))
            {
                if (candidate.StartsWith('~') || AsPath(candidate) is not null)
                {
                    CheckPath(candidate, project, reasons);
                }
                else if (_service is not null && ProjectPaths.IsInside(_service, project) && candidate.IndexOfAny(['/', '\\']) >= 0
                    && !candidate.Contains("://", StringComparison.Ordinal)
                    && ProjectPaths.Full(candidate, project) is { } full && ProjectPaths.IsInside(full, _service))
                {
                    // A relative path from a folder that holds the service, such as src/EdgeHub/appsettings.json.
                    reasons.Add(Service);
                }
            }
        }
    }

    /// <summary>Judges one path read from the project: outside it, in the service, in a protected folder, or abridged.</summary>
    private void CheckPath(string path, string? project, List<string> reasons)
    {
        if (project is null)
        {
            // The reason is already given: no project, or one too wide.
            return;
        }

        if (path.StartsWith('~') || ProjectPaths.Full(AsPath(path) ?? path, project) is not { } full || !ProjectPaths.IsInside(full, project))
        {
            reasons.Add(Outside);
            return;
        }

        if (_service is not null && ProjectPaths.IsInside(full, _service))
        {
            reasons.Add(Service);
        }

        CheckSegments(full, reasons);
    }

    /// <summary>A protected folder or a short name anywhere in the path. Windows ignores a final dot and reads a stream (<c>::$…</c>) as its file.</summary>
    private static void CheckSegments(string fullPath, List<string> reasons)
    {
        foreach (string part in fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Skip(1))
        {
            string segment = part.Split(':')[0].TrimEnd('.', ' ');
            if (ProtectedFolders.Contains(segment))
            {
                reasons.Add(InFolder(segment));
            }
            else if (ShortNameSegment().IsMatch(segment))
            {
                reasons.Add(ShortName);
            }
        }
    }

    private static string InFolder(string name) => $"touche au dossier {name.ToLowerInvariant()}";

    /// <summary>The command as the rules read it: no quotes, line continuations joined, plain dashes.</summary>
    private static string Plain(string command)
    {
        string joined = LineContinuation().Replace(command, " ");
        var plain = new System.Text.StringBuilder(joined.Length);
        foreach (char c in joined)
        {
            if (c is '"' or '\'')
            {
                continue;
            }

            plain.Append(c is >= '\u2010' and <= '\u2015' or '\u2212' ? '-' : c);
        }

        return plain.ToString();
    }

    /// <summary>The word, and what follows a <c>-Param:</c>, or a drive letter inside it (<c>@C:\…</c>, <c>-Path:C:\…</c>).</summary>
    private static IEnumerable<string> Candidates(string word)
    {
        yield return word;
        if (word.StartsWith('-') && word.IndexOf(':', StringComparison.Ordinal) is var colon and > 0 && colon < word.Length - 1)
        {
            yield return word[(colon + 1)..];
        }

        foreach (Match drive in InnerDrive().Matches(word))
        {
            if (drive.Index > 0)
            {
                yield return word[drive.Index..];
            }
        }
    }

    private static bool NamesAFolderElsewhere(string command) =>
        FolderFunction().IsMatch(command)
        || Variable().Matches(command).Any(found =>
        {
            string name = found.Groups["name"].Value;
            return OutsideVariables.Contains(name) || (found.Groups["separator"].Success && !HereVariables.Contains(name));
        });

    /// <summary>The word as a path when it is one that may lead elsewhere, or null for a plain relative word.</summary>
    private static string? AsPath(string word)
    {
        if (GitBashDrive().Match(word) is { Success: true } drive)
        {
            // /c/Users/… in Git Bash is C:\Users\….
            return $"{drive.Groups["drive"].Value}:\\{drive.Groups["rest"].Value}";
        }

        // C:\x, C:x (the current folder of drive C), \\server\share, ..\x, \x (the root of the drive).
        if (DriveWord().IsMatch(word) || word.StartsWith('\\') || UpFolder().IsMatch(word))
        {
            return word;
        }

        // /etc/x: the root of a drive. A single /x is a switch (del /s, dir /b), and /dev/null is nowhere.
        if (SlashRooted().IsMatch(word) && !word.Equals("/dev/null", StringComparison.Ordinal))
        {
            return word;
        }

        return null;
    }

    /// <summary>Every text in a tool's input, nested ones included, up to a reasonable depth.</summary>
    private static IEnumerable<string> Texts(JsonElement element, int depth)
    {
        if (depth > 8)
        {
            yield break;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                yield return element.GetString()!;
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    foreach (string text in Texts(property.Value, depth + 1))
                    {
                        yield return text;
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    foreach (string text in Texts(item, depth + 1))
                    {
                        yield return text;
                    }
                }

                break;
            default:
                break;
        }
    }

    /// <summary>The words of a command: a quoted text whole, otherwise what lies between spaces and shell signs.</summary>
    [GeneratedRegex("\"[^\"]*\"|'[^']*'|[^\\s\"'|;&<>(),=@]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"\\\r?\n|`\r?\n")]
    private static partial Regex LineContinuation();

    [GeneratedRegex(@"(?<![\w.-])\.(?<name>git|claude|vscode|husky)\.*(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex ProtectedWord();

    [GeneratedRegex(@"\b(?:git|claude|vscode|husky)~\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShortNameWord();

    [GeneratedRegex(@"~\d+$")]
    private static partial Regex ShortNameSegment();

    [GeneratedRegex(@"\b(?:HKCU|HKLM|HKCR|HKU|HKCC)(?::|\\)|\bRegistry::|\breg(?:\.exe)?\s+(?:add|delete|import|copy|restore|load)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegistryWord();

    [GeneratedRegex(@"\b(?:powershell|pwsh)(?:\.exe)?\b[^|;&\n]*\s-(?:e|ec|en\w*)(?=\s)|\b(?:invoke-expression|iex)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ObscuredCommand();

    /// <summary>A change of folder at the start of a command, and its target if any.</summary>
    [GeneratedRegex(@"(?:^|[;&|(\n{])\s*(?:cd|chdir|pushd|sl|set-location|push-location)(?=\s|$|[;&|)])(?:[ \t]+(?<target>[^\s;&|)]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeFolder();

    [GeneratedRegex(@"\b(?:GetFolderPath|GetTempPath|ExpandEnvironmentVariables)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FolderFunction();

    [GeneratedRegex(@"(?:%(?<name>[A-Za-z_][\w()]*)%|\$\{env:(?<name>[A-Za-z_][\w()]*)\}|\$env:(?<name>[A-Za-z_][\w()]*)|\$\{?(?<name>[A-Za-z_]\w*)\}?)(?<separator>[\\/])?")]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]")]
    private static partial Regex InnerDrive();

    [GeneratedRegex(@"^/(?<drive>[A-Za-z])/(?<rest>.*)$")]
    private static partial Regex GitBashDrive();

    [GeneratedRegex(@"^[A-Za-z]:")]
    private static partial Regex DriveWord();

    [GeneratedRegex(@"^/[^/]+/")]
    private static partial Regex SlashRooted();

    [GeneratedRegex(@"(?:^|[\\/])\.\.(?:[\\/]|$)")]
    private static partial Regex UpFolder();
}
