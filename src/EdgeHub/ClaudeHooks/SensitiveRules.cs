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
    public const string Unreadable = "signes que la tablette ne lit pas";
    public const string GitSettings = "change la configuration de git";
    public const string Alias = "définit un alias";
    public const string Settings = "change des réglages du système ou d'un service";
    public const string Piped = "fichiers choisis par la commande elle-même";
    public const string NotListed = "hors de la liste de la tablette";
    public const string RemoteFolder = "un dossier du projet porte le nom du dépôt distant";
    public const string TooManyFolders = "trop de changements de dossier pour être suivis";

    /// <summary>
    /// The signs a command may not hold to be allowed from the tablet, whatever the shell: variables, escapes, wildcards,
    /// sub-expressions, blocks, input redirections, a lone <c>&amp;</c>. With them, what runs is not what the card shows.
    /// </summary>
    private const string SignsToReadOnThePc = "`^$%(){}[]*?<!&";

    /// <summary>Files that MSBuild, the SDK or NuGet read from the folders above a project: they change how it is built.</summary>
    private static readonly HashSet<string> BuildFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props",
        "Directory.Solution.props", "Directory.Solution.targets", "global.json", "NuGet.config",
    };

    /// <summary>The tools whose input Claude Code describes: the others (an MCP server's…) are judged on every text.</summary>
    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "Bash", "PowerShell", "Write", "Edit", "MultiEdit", "NotebookEdit", "Read", "Glob", "Grep",
    };

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>Beyond this, the folders a command goes through are not followed, and the request is sensitive.</summary>
    private const int MaxChangesOfFolder = 16;

    /// <summary>Folders that change how git, Claude Code or VS Code behave: writing there can run code later.</summary>
    private static readonly HashSet<string> ProtectedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".claude", ".vscode", ".husky", ".githooks" };

    /// <summary>Files that make git or Claude Code run a program later: git hook managers, the project's MCP servers.</summary>
    private static readonly HashSet<string> ProtectedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mcp.json", "lefthook.yml", ".lefthook.yml", "lefthook-local.yml", ".pre-commit-config.yaml",
    };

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
        new(@"\brobocopy\b[^|;&\n]*\s/(?:mir|purge)\b|\bfind\b[^|;&\n]*\s-delete\b|\bDirectory\]::Delete\b|\bshutil\.rmtree\b|\brimraf\b", "suppression récursive"),
        // git checkout -- . and git restore throw away changes as reset --hard does; restore --staged only unstages.
        new(@"\bgit\b[^|;&\n]*\scheckout\b[^|;&\n]*\s(?:--(?=\s)|\.(?=\s|$)|-f(?=\s|$)|--force\b)", "efface des modifications"),
        new(@"\bgit\b[^|;&\n]*\srestore\b(?![^|;&\n]*\s(?:--staged\b|(?-i:-S)(?=\s)))|\bgit\b[^|;&\n]*\srestore\b[^|;&\n]*\s(?:--worktree\b|(?-i:-W)(?=\s))", "efface des modifications"),
        new(@"\bgit\b[^|;&\n]*\sbranch\b[^|;&\n]*\s(?:(?-i:-[a-zA-Z]*[DMC])(?=\s|$)|-f(?=\s|$)|--force\b)", "supprime ou écrase une branche"),
        new(@"\bgit\b[^|;&\n]*\sstash\s+(?:drop|clear)\b", "supprime du travail mis de côté"),
        new(@"\bgit\b[^|;&\n]*\s(?:reflog\s+(?:expire|delete)\b|gc\b[^|;&\n]*\s--prune\b|update-ref\s+-d\b|filter-branch\b|filter-repo\b)", "réécrit l'historique"),
    ];

    // The pieces of the tablet's list. A word is a name, a branch or a path, a drive letter at most before a colon: never an
    // option (-f), a response file (@x.rsp), a provider path (env:, alias:), a URL or an assignment (X=1). A quoted text
    // holds no quote of the other kind and does not end with \, which Windows PowerShell 5.1 would pass on as more
    // arguments. A ref never starts with + (forced) nor : (deleted). A remote is origin or upstream, never a folder.
    private const string Word = @"(?:[A-Za-z]:)?[\w.\\/][\w.@~\\/-]*";
    private const string Quoted = @"(?:""[^""]*(?<!\\)""|'[^'""]*(?<!\\)')";
    private const string Option = @"--?[a-zA-Z][\w-]*(?:[=:](?:[\w.@~\\/:,=-]+|" + Quoted + "))?";
    private const string Remote = "(?-i:origin|upstream)";
    private const string Ref = @"[\w.@/][\w.@/-]*(?::[\w.@/][\w.@/-]*)?";
    private const string Package = @"(?:@[\w.-]+/)?\w[\w.-]*(?:@[\w.-]+)?";
    private const string Args = @"(?:\s+(?:" + Word + "|" + Quoted + "|" + Option + "|--))*";

    /// <summary>After <c>--</c>, what goes to the project's own script or program.</summary>
    private const string ScriptArgs = @"(?:\s+--(?:\s+(?:[\w.\\/][\w.\\/-]*|" + Quoted + @"|--?[a-zA-Z][\w-]*(?:=[\w.~/-]+)?))*)?";

    /// <summary>
    /// A word dotnet would run or load by itself (a single-file program, a project file of MSBuild's own, a response file,
    /// a library): only the project's own .csproj or .sln are built.
    /// </summary>
    private const string DotnetWord = @"(?![^\s]*\.(?:cs|csx|vb|fs|fsx|proj|targets|props|rsp|dll|exe)(?:\s|$))(?:[A-Za-z]:)?[\w.\\/][\w.\\/-]*";

    /// <summary>The ordinary options of dotnet's build commands, by their name.</summary>
    private const string DotnetOptions = @"-c\s+\w+|--configuration\s+\w+|-f\s+[\w.-]+|--framework\s+[\w.-]+|-v\s+\w+|--verbosity\s+\w+|--no-build|--no-restore|--nologo|--no-incremental|-warnaserror|--verify-no-changes|--project\s+" + DotnetWord + @"|-p:Configuration=\w+";

    /// <summary>
    /// The commands the tablet may allow, each a regular expression for a whole command of a chain (case ignored). The
    /// rest is answered on the PC. A build, the tests or an install run the project's code, as they would on the PC; no
    /// option may make them run a program the command itself names.
    /// </summary>
    public static IReadOnlyList<string> TabletDefaults { get; } =
    [
        // git: what Claude Code asks for most, without what forces, deletes, configures or runs something else.
        @"git\s+status(?:\s+(?:-s|-b|-sb|--short|--branch|--porcelain(?:=v[12])?|-u(?:no|normal|all)?))*",
        @"git\s+(?:diff|log|show)(?:\s+(?:" + Word + @"|-\d+|(?!--(?:output|ext-diff|textconv)\b)--?[a-zA-Z][\w-]*(?:=[\w.~/-]+)?|--))*",
        @"git\s+add(?:\s+(?:-A|--all|-u|--update|-N|--intent-to-add|--|" + Word + "))+",
        // A message is required: without one, git would wait for an editor.
        @"git\s+commit(?=[^\n]*\s(?:-m|-am|--message)\s)(?:\s+(?:-a|--all|-q|--quiet|(?-i:-s)|--signoff|(?:-m|-am|--message)\s+" + Quoted + "))+",
        @"git\s+push(?:\s+(?:-u|--set-upstream|--follow-tags|--tags|--dry-run))*(?:\s+" + Remote + @"(?:\s+" + Ref + @")?)?(?:\s+(?:-u|--set-upstream|--follow-tags|--tags))*",
        @"git\s+(?:checkout\s+(?-i:-b)|switch\s+(?:(?-i:-c)|--create))\s+" + Ref + @"(?:\s+" + Ref + ")?",
        @"git\s+switch\s+" + Ref,
        @"git\s+(?:pull(?:\s+(?:--rebase|--ff-only|--no-rebase|--autostash))*|fetch(?:\s+(?:--all|--prune|--tags))*)(?:\s+" + Remote + @"(?:\s+" + Ref + ")?)?",
        @"git\s+stash(?:\s+(?:push|pop|list|show|apply)(?:\s+(?:-u|--include-untracked|(?:-m|--message)\s+" + Quoted + "))*)?",
        @"git\s+restore\s+--staged(?:\s+(?:--|" + Word + "))+",
        @"git\s+branch(?:\s+(?:-a|-v|-vv|-r|--all|--show-current|--list))*(?:\s+(?:(?-i:-d)\s+)?" + Ref + ")?",
        @"git\s+merge(?:\s+(?:--no-ff|--ff-only|--no-edit))*\s+" + Ref,
        @"git\s+rev-parse(?:\s+(?:--abbrev-ref|--short|--show-toplevel|--verify|" + Ref + "))+",
        @"git\s+remote(?:\s+-v)?",
        @"git\s+(?:rm|mv)(?:\s+(?:--cached|--|" + Word + "))+",
        @"git\s+tag(?:\s+(?:-l|--list|" + Ref + "))?",
        // .NET: options by their name, none that names a program, a logger, a package source or a response file. Only
        // test knows the test options; only run and test pass what follows -- on (to the program, to the tests).
        @"dotnet\s+(?:build|restore|clean|format|pack)(?:\s+(?:" + DotnetWord + "|" + DotnetOptions + "))*",
        @"dotnet\s+run(?:\s+(?:" + DotnetWord + "|" + DotnetOptions + "))*" + ScriptArgs,
        @"dotnet\s+test(?:\s+(?:" + DotnetWord + "|" + DotnetOptions + @"|--filter\s+(?:" + Quoted + @"|[\w.~=-]+)|--logger\s+(?:""console;verbosity=\w+""|console|trx)|--collect:""XPlat Code Coverage""))*" + ScriptArgs,
        @"dotnet\s+(?:add|remove)(?:\s+" + Word + @")?\s+(?:package|reference)\s+" + Word + @"(?:\s+(?:-v|--version)\s+[\w.-]+)?",
        @"dotnet\s+(?:--version|--info|--list-sdks|--list-runtimes)",
        @"dotnet\s+sln(?:\s+[\w.\\/-]+)?\s+(?:add|remove|list)(?:\s+[\w.\\/-]+)*",
        @"dotnet\s+list(?:\s+[\w.\\/-]+)?\s+(?:package|reference)(?:\s+--(?:outdated|vulnerable|deprecated|include-transitive))*",
        // npm: never global, never another registry nor a folder or an address as a package.
        @"npm\s+(?:install|i|ci|test|t|start|uninstall|un|run|run-script)(?:\s+(?:" + Package + "|--save-dev|-D|--save-exact|-E|--no-save|--legacy-peer-deps|--silent|--if-present))*" + ScriptArgs,
        @"npm\s+(?:ls|list|outdated)(?:\s+--depth=\d+)?",
        // npx: each tool with the options that load no module and no configuration.
        @"npx\s+(?:tsc(?:\s+(?:--noEmit|-b|--build|-p\s+[\w.\\/-]+|--project\s+[\w.\\/-]+|--pretty|[\w.\\/][\w.\\/-]*))*|eslint(?:\s+(?:--fix|--max-warnings\s+\d+|[\w.\\/][\w.\\/-]*))*|prettier(?:\s+(?:--write|--check|-w|-l|--list-different|[\w.\\/][\w.\\/-]*))*|vitest(?:\s+(?:run|watch|--run|--coverage|[\w.\\/][\w.\\/-]*))*|jest(?:\s+(?:--ci|--coverage|--runInBand|[\w.\\/][\w.\\/-]*))*|playwright\s+test(?:\s+(?:--headed|--project=[\w-]+|[\w.\\/][\w.\\/-]*))*)",
        @"gh\s+pr\s+(?:create|view|status|checks|list)" + Args,
        @"gh\s+(?:run|issue)\s+(?:list|view)(?:\s+(?:\d+|--limit\s+\d+|--log-failed|--web))*",
        // Folders, and what only reads or shows.
        @"(?:mkdir|md)(?:\s+-p)?(?:\s+" + Word + ")+",
        @"New-Item(?=(?:\s+\S+)*?\s+-ItemType\s+Directory\b)(?:\s+(?:-ItemType\s+Directory|-Force|-Path\s+" + Word + "|" + Word + "))+",
        @"(?:cd|chdir|Set-Location|sl|Push-Location|pushd)\s+" + Word,
        @"(?:pwd|Get-Location)",
        @"(?:ls|dir|Get-ChildItem|gci|cat|type|Get-Content|gc)(?:\s+(?:-[a-zA-Z]+(?:\s+\d+)?|" + Word + "))*",
        @"Test-Path(?:\s+(?:-Path\s+|-LiteralPath\s+)?" + Word + @")(?:\s+-PathType\s+(?:Leaf|Container))?",
        @"(?:grep|Select-String|sls|findstr)(?:\s+(?:-[a-zA-Z]+|--[a-z][\w-]*(?:=[\w.,-]+)?|" + Quoted + "|" + Word + "))*",
        @"(?:echo|Write-Output)(?:\s+(?:" + Quoted + @"|[\w.\\/][\w.@~\\/-]*))*",
        @"(?:tail|head)(?:\s+-n)?(?:\s+-?\d+)?",
        @"Select-Object(?:\s+(?:-(?:First|Last|Skip)\s+\d+|-ExpandProperty\s+\w+|-Property\s+[\w,]+))+",
        @"(?:Out-String|Out-Null|ConvertFrom-Json|sort|uniq|wc(?:\s+-[lwc])?|Measure-Object(?:\s+-Line)?)",
    ];

    private readonly (Regex Pattern, string Reason)[] _rules;
    private readonly Regex[] _listed;
    private readonly string? _service;
    private readonly string? _profile;

    /// <param name="rules">The command rules: <see cref="Defaults"/>, or those of the settings.</param>
    /// <param name="serviceFolder">The Edge Hub service's own folder: no request may change it from the tablet.</param>
    /// <param name="userProfile">The user's profile; by default the current user's.</param>
    /// <param name="tabletCommands">Commands the tablet may allow besides <see cref="TabletDefaults"/>: those of the settings.</param>
    public SensitiveRules(IEnumerable<SensitiveRule> rules, string? serviceFolder = null, string? userProfile = null, IEnumerable<string>? tabletCommands = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _listed = TabletDefaults.Concat(tabletCommands ?? [])
            .Select(pattern => new Regex(Whole(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout))
            .ToArray();
        _rules = rules
            .Select(rule => (new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout), rule.Reason))
            .ToArray();
        _service = string.IsNullOrWhiteSpace(serviceFolder) ? null : ProjectPaths.Full(serviceFolder, serviceFolder);
        string profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _profile = string.IsNullOrWhiteSpace(profile) ? null : ProjectPaths.Full(profile, profile);
    }

    /// <summary>A command of the tablet's list read whole, as the service compiles it, or its error in French, or null.</summary>
    public static string? TabletCommandError(string? pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? "le motif est vide" : PatternError(Whole(pattern));

    /// <summary>A pattern of the tablet's list, matched against a whole command.</summary>
    private static string Whole(string pattern) => $@"\A(?:{pattern})\z";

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
            // The zero-width joiner holds emojis together; tabs and line breaks show. The Hangul fillers and the blank
            // Braille pattern are letters or symbols that show as nothing.
            if ((category == UnicodeCategory.Format && c != '\u200D')
                || (category == UnicodeCategory.Control && c is not ('\t' or '\n' or '\r'))
                || c is '\u115F' or '\u1160' or '\u3164' or '\uFFA0' or '\u2800')
            {
                return true;
            }
        }

        return false;
    }

    /// <param name="toolName">The tool Claude Code asks for: PowerShell reads <c>\</c> as a folder separator, the others as an escape.</param>
    /// <param name="toolInput">The tool's input: its <c>command</c>, the file it writes, or anything else.</param>
    /// <param name="cwd">The session's folder, taken as the project's folder.</param>
    public Sensitivity Check(string? toolName, JsonElement? toolInput, string? cwd)
    {
        var reasons = new List<string>();
        string? project = CheckProject(cwd, reasons);

        string? command = Text(toolInput, "command");
        string[] files = FileFields.Select(field => Text(toolInput, field)).OfType<string>().ToArray();
        if (command is not null)
        {
            CheckCommand(command, string.Equals(toolName, "PowerShell", StringComparison.OrdinalIgnoreCase), project, reasons);
        }

        foreach (string file in files)
        {
            if (HasHiddenCharacters(file))
            {
                reasons.Add(Hidden);
            }

            CheckPath(file, project, reasons);
        }

        if ((toolName is null || !KnownTools.Contains(toolName)) && toolInput is { } other)
        {
            // Another tool (an MCP server's…): every text it holds that may name a path is judged like a file, whatever
            // its field: a word without spaces (.claude/settings.json), or a path that leads elsewhere.
            foreach (string text in Texts(other, depth: 0))
            {
                if (HasHiddenCharacters(text))
                {
                    reasons.Add(Hidden);
                }

                bool oneWord = !text.Any(char.IsWhiteSpace) && !text.Contains("://", StringComparison.Ordinal);
                if (oneWord || AsPath(text) is not null || text.StartsWith('~'))
                {
                    CheckPath(text, project, reasons);
                }
            }
        }

        // Only Claude Code's own tools may be allowed from the tablet, and a shell only with a command it can read.
        bool shell = toolName is "Bash" or "PowerShell";
        if (toolName is null || !KnownTools.Contains(toolName) || (shell && command is null))
        {
            reasons.Add($"{NotListed} : {toolName ?? "?"}");
        }

        if (toolInput is { ValueKind: JsonValueKind.Object } input
            && input.TryGetProperty("dangerouslyDisableSandbox", out JsonElement sandbox)
            && sandbox.ValueKind == JsonValueKind.True)
        {
            reasons.Add(NoSandbox);
        }

        // « hors de la liste » only alone: the card shows it as « À répondre sur le PC » with the command it names.
        if (reasons.Count > 1)
        {
            reasons.RemoveAll(reason => reason.StartsWith(NotListed, StringComparison.Ordinal));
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
        // A folder that is not a full path (C:, repo\x) would be read from the service's own folder.
        if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd) || ProjectPaths.Full(cwd, cwd) is not { } project)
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

    private void CheckCommand(string command, bool powerShell, string? project, List<string> reasons)
    {
        if (HasHiddenCharacters(command))
        {
            reasons.Add(Hidden);
        }

        // A carriage return alone shows as nothing, and ends a statement in PowerShell.
        bool loneReturn = LoneCarriageReturn().IsMatch(command);

        // A commit message written as Claude Code writes it runs nothing: the rest of the command is judged without it.
        command = LiteralMessages(command, powerShell);
        if (SignsToRead(command, powerShell) is { } signs)
        {
            reasons.Add($"{Unreadable} : {signs}{(loneReturn ? " CR" : "")}");
        }
        else if (loneReturn)
        {
            reasons.Add($"{Unreadable} : CR");
        }

        string plain = Plain(command);
        if (GitSettingsWord().IsMatch(plain))
        {
            reasons.Add(GitSettings);
        }

        if (AliasWord().IsMatch(plain))
        {
            reasons.Add(Alias);
        }

        if (SettingsWord().IsMatch(plain))
        {
            reasons.Add(Settings);
        }

        if (PipedWriter().IsMatch(plain))
        {
            reasons.Add(Piped);
        }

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
            reasons.Add(InFolder("." + folder.Groups["name"].Value));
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

        // Each cd is read from where the previous one led (cd src; cd EdgeHub reaches src\EdgeHub), and a relative path
        // of the command from every folder it may run in. A path that may lead elsewhere is read from the project: from
        // there, ..\ goes furthest. Past a few changes of folder, the paths are not followed: their cost grows too fast.
        MatchCollection changes = ChangeFolder().Matches(plain);
        if (changes.Count > MaxChangesOfFolder)
        {
            reasons.Add(TooManyFolders);
            return;
        }

        var folders = new List<string> { project };
        foreach (Match cd in changes)
        {
            string target = cd.Groups["target"].Value.Trim();
            if (GitBashDrive().IsMatch(target))
            {
                // cd /c/Users/… in Git Bash is cd C:\Users\…, the project's own folder maybe.
                target = AsPath(target)!;
            }

            if (target.Length == 0 || target == "-" || target.StartsWith('~') || target.StartsWith('/') || target.StartsWith('\\'))
            {
                // cd alone is the home folder in Bash; cd - the previous one; / and \ a drive's root.
                reasons.Add(Outside);
            }
            else if (CheckPath(target, project, reasons, from: folders[^1]) is { } reached)
            {
                folders.Add(reached);
            }
        }

        // git takes a remote it does not know for a folder of that name, and runs that folder's hooks.
        foreach (Match remote in RemoteCommand().Matches(plain))
        {
            foreach (string name in remote.Groups["rest"].Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if ((name.Equals("origin", StringComparison.OrdinalIgnoreCase) || name.Equals("upstream", StringComparison.OrdinalIgnoreCase))
                    && folders.Any(folder => Path.Exists(Path.Combine(folder, name)) || Path.Exists(Path.Combine(folder, name + ".git"))))
                {
                    reasons.Add(RemoteFolder);
                }
            }
        }

        foreach (Match word in Words().Matches(command))
        {
            // A quoted text is a message or a pattern: only what may lead elsewhere is judged in it.
            bool quoted = word.Value.StartsWith('"') || word.Value.StartsWith('\'');
            foreach (string candidate in Candidates(word.Value.Trim('"', '\'')))
            {
                if (candidate.StartsWith('~') || AsPath(candidate) is not null)
                {
                    CheckPath(candidate, project, reasons);
                }
                else if (!candidate.Contains("://", StringComparison.Ordinal))
                {
                    foreach (string folder in folders)
                    {
                        if (ProjectPaths.Full(candidate, folder) is not { } full)
                        {
                            continue;
                        }

                        if (_service is not null && ((candidate.IndexOfAny(['/', '\\']) >= 0 && ProjectPaths.IsInside(full, _service)) || IsBuildFileOfTheService(full)))
                        {
                            // A relative path that reaches the service (src/EdgeHub/appsettings.json), or a file it is built with.
                            reasons.Add(Service);
                        }

                        if (!quoted && ProjectPaths.IsInside(full, project))
                        {
                            // A protected folder or file named from here (> .mcp.json, .githooks/pre-commit), or a short name
                            // with an extension (DIRECT~1.PRO). HEAD~1 is a commit, not a short name.
                            CheckSegments(full, reasons, bareShortNames: false);
                        }
                    }
                }
            }
        }

        // « hors de la liste » only when nothing else says why the card is red.
        if (reasons.Count == 0 && Unlisted(command) is { } refused)
        {
            reasons.Add($"{NotListed} : {refused}");
        }
    }

    /// <summary>
    /// The command with Claude Code's literal messages as a plain <c>"…"</c>: in Bash a heredoc whose end word is quoted
    /// (<c>"$(cat &lt;&lt;'EOF' … EOF)"</c>), in PowerShell a literal here-string (<c>@'…'@</c>). Neither expands nor runs
    /// anything. They are only taken as the message of <c>git commit</c>, <c>git stash push</c> or <c>gh pr create</c>,
    /// outside quotes, where the shell reads them so, and only whole: a message whose end line comes early is not one.
    /// </summary>
    private static string LiteralMessages(string command, bool powerShell)
    {
        var read = new System.Text.StringBuilder(command.Length);
        int segmentStart = 0;
        char quote = '\0';
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote == '\0')
            {
                if ((powerShell ? c == '@' : c == '"')
                    && LiteralAt(command, i, powerShell) is { } literal
                    && MessageFlag().IsMatch(read.ToString(segmentStart, read.Length - segmentStart)))
                {
                    read.Append("\"…\"");
                    i += literal.Length - 1;
                    continue;
                }

                if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c is ';' or '|' or '&' or '\n' or '\r')
                {
                    segmentStart = read.Length + 1;
                }
            }
            else if (c == quote)
            {
                quote = '\0';
            }

            read.Append(c);
        }

        return read.ToString();
    }

    /// <summary>The literal message of the shell that starts here, or null; one too long to tell is none.</summary>
    private static Match? LiteralAt(string command, int at, bool powerShell)
    {
        try
        {
            Match literal = (powerShell ? HereString() : HeredocMessage()).Match(command, at);
            return literal.Success ? literal : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The first command of the chain the tablet's list does not hold, cut at 40 characters, or null.</summary>
    private string? Unlisted(string command)
    {
        foreach (string part in Segments(command))
        {
            string segment = part.Trim();
            while (Redirection().Match(segment) is { Success: true } redirection)
            {
                segment = segment[..redirection.Index].TrimEnd();
            }

            if (segment.Length == 0)
            {
                continue;
            }

            bool listed;
            try
            {
                listed = _listed.Any(pattern => pattern.IsMatch(segment));
            }
            catch (RegexMatchTimeoutException)
            {
                listed = false;
            }

            if (!listed)
            {
                return segment.Length > 40 ? segment[..40] + "…" : segment;
            }
        }

        return null;
    }

    /// <summary>The commands of a chain: what lies between &amp;&amp;, ||, ;, |, a lone &amp; and line breaks, outside quotes.</summary>
    private static List<string> Segments(string command)
    {
        var segments = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
                current.Append(c);
                continue;
            }

            bool redirects = c == '&' && ((i > 0 && command[i - 1] == '>') || (i + 1 < command.Length && command[i + 1] == '>'));
            if (c is ';' or '|' or '\n' or '\r' || (c == '&' && !redirects))
            {
                segments.Add(current.ToString());
                current.Clear();
                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }

            current.Append(c);
        }

        segments.Add(current.ToString());
        return segments;
    }

    /// <summary>
    /// Judges one path read from <paramref name="from"/> (the project by default): outside the project, in the service
    /// or one of the files it is built with, in a protected folder, or abridged. Returns its full path when it is in the project.
    /// </summary>
    private string? CheckPath(string path, string? project, List<string> reasons, string? from = null)
    {
        if (project is null)
        {
            // The reason is already given: no project, or one too wide.
            return null;
        }

        if (path.StartsWith('~') || ProjectPaths.Full(AsPath(path) ?? path, from ?? project) is not { } full || !ProjectPaths.IsInside(full, project))
        {
            reasons.Add(Outside);
            return null;
        }

        if (_service is not null && (ProjectPaths.IsInside(full, _service) || IsBuildFileOfTheService(full)))
        {
            reasons.Add(Service);
        }

        CheckSegments(full, reasons);
        return full;
    }

    /// <summary>A file such as Directory.Build.props in the service's folder or one above it: the service is built with it.</summary>
    private bool IsBuildFileOfTheService(string fullPath) =>
        _service is not null
        && BuildFiles.Contains(Path.GetFileName(fullPath))
        && Path.GetDirectoryName(fullPath) is { } folder
        && ProjectPaths.IsInside(_service, folder);

    /// <summary>
    /// The signs of <see cref="SignsToReadOnThePc"/> the command holds, and its typographic quotes (PowerShell takes them
    /// for quotes), or null. Bash and cmd read <c>\</c> as an escape; <c>&amp;&amp;</c> and <c>2&gt;&amp;1</c> stay readable.
    /// </summary>
    private static string? SignsToRead(string command, bool powerShell)
    {
        var signs = new List<char>();
        foreach (char c in ReadableAmpersands().Replace(command, " "))
        {
            bool unreadable = SignsToReadOnThePc.Contains(c, StringComparison.Ordinal)
                || c is >= '\u2018' and <= '\u201F'
                || (c == '\\' && !powerShell);
            if (unreadable && !signs.Contains(c))
            {
                signs.Add(c);
            }
        }

        // In PowerShell, @name spreads a variable's items as arguments (a scoped package such as @types/node is a word).
        if (powerShell && Splat().IsMatch(command) && !signs.Contains('@'))
        {
            signs.Add('@');
        }

        return signs.Count == 0 ? null : string.Join(' ', signs);
    }

    /// <summary>A protected folder or a short name anywhere in the path. Windows ignores a final dot and reads a stream (<c>::$…</c>) as its file.</summary>
    private static void CheckSegments(string fullPath, List<string> reasons, bool bareShortNames = true)
    {
        foreach (string part in fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Skip(1))
        {
            string segment = part.Split(':')[0].TrimEnd('.', ' ');
            if (ProtectedFolders.Contains(segment))
            {
                reasons.Add(InFolder(segment));
            }
            else if (ProtectedFiles.Contains(segment))
            {
                reasons.Add($"touche à {segment.ToLowerInvariant()}, qui lance du code plus tard");
            }
            else if (ShortNameWithExtension().IsMatch(segment) || (bareShortNames && ShortNameSegment().IsMatch(segment)))
            {
                reasons.Add(ShortName);
            }
        }
    }

    private static string InFolder(string name) => $"touche au dossier {name.ToLowerInvariant()}";

    /// <summary>
    /// The command as the rules read it: no quotes, line continuations joined, plain dashes, and commas between words
    /// (PowerShell passes <c>push,--force</c> as two arguments).
    /// </summary>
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

            plain.Append(c switch
            {
                >= '\u2010' and <= '\u2015' or '\u2212' => '-',
                ',' => ' ',
                _ => c,
            });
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

        // C:\x, C:x (the current folder of drive C), \\server\share and //server/share, ..\x, \x (the root of the drive).
        // / and /. alone: the root of the drive.
        if (word is "/" or "/." || DriveWord().IsMatch(word) || word.StartsWith('\\') || UncSlashes().IsMatch(word) || UpFolder().IsMatch(word))
        {
            return word;
        }

        // /etc/x and /Users: the root of a drive. A single /x is a switch (del /s, dir /b), and /dev/null is nowhere.
        if ((SlashRooted().IsMatch(word) || RootFolder().IsMatch(word)) && !word.Equals("/dev/null", StringComparison.Ordinal))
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

    [GeneratedRegex(@"(?<![\w.-])\.(?<name>git|claude|vscode|husky|githooks)\.*(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex ProtectedWord();

    [GeneratedRegex(@"\b(?:git|claude|vscode|husky|githooks)~\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShortNameWord();

    [GeneratedRegex(@"~\d+$")]
    private static partial Regex ShortNameSegment();

    [GeneratedRegex(@"\b(?:HKCU|HKLM|HKCR|HKU|HKCC)(?::|\\)|\bRegistry::|\breg(?:\.exe)?\s+(?:add|delete|import|copy|restore|load)\b|\bregedit(?:\.exe)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegistryWord();

    // PowerShell takes -enc as well as /enc, and Start-Process passes '-enc','…' as two arguments.
    [GeneratedRegex(@"\b(?:powershell|pwsh)(?:\.exe)?\b[^|;&\n]*\s[-/](?:e|ec|en\w*)(?=\s)|\b(?:invoke-expression|iex)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ObscuredCommand();

    /// <summary>git config that writes (core.hooksPath, core.fsmonitor run programs later), and git -c name=value.</summary>
    [GeneratedRegex(@"\bgit\b[^|;&\n]*\sconfig\b(?![^|;&\n]*\s(?:--get\S*|--list|-l)(?=\s|$))|\bgit\b[^|;&\n]*\s-c\s+\S+=", RegexOptions.IgnoreCase)]
    private static partial Regex GitSettingsWord();

    /// <summary>A name given to another command: the card would show the name, not what runs.</summary>
    [GeneratedRegex(@"\b(?:set-alias|new-alias|sal|nal|doskey)\b|(?:^|[;&|\n])\s*alias\s", RegexOptions.IgnoreCase)]
    private static partial Regex AliasWord();

    /// <summary>Settings kept outside any file of the project: environment variables, user secrets, the service's sections.</summary>
    [GeneratedRegex(@"\bsetx\b|\buser-secrets\b|\b(?:ASPNETCORE|DOTNET)_\w+|\b(?:ClaudeCode|Security|Server)(?:__|:)\w", RegexOptions.IgnoreCase)]
    private static partial Regex SettingsWord();

    /// <summary>A pipeline into a command that writes, moves, deletes or runs: the files it touches are not on the card.</summary>
    [GeneratedRegex(@"\|\s*(?:set-content|sc|add-content|ac|out-file|clear-content|clc|rename-item|rni|ren|move-item|mi|move|mv|copy-item|cpi|copy|cp|remove-item|ri|rm|del|erase|rd|rmdir|xargs|tee|tee-object|set-itemproperty|sp|invoke-item|ii|foreach-object|foreach|start-process|saps|start|new-item|ni)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PipedWriter();

    /// <summary>The ampersands a reader takes in at a glance: <c>&amp;&amp;</c>, and redirections such as <c>2&gt;&amp;1</c> or <c>&amp;&gt;</c>.</summary>
    [GeneratedRegex(@"&&|\d?>&\d|&>")]
    private static partial Regex ReadableAmpersands();

    [GeneratedRegex(@"^//[^/]")]
    private static partial Regex UncSlashes();

    /// <summary>Claude Code's commit message in Bash, from here: its end line is the first line that is exactly EOF.</summary>
    [GeneratedRegex(@"\G""\$\(cat <<'EOF'(?=\r?\n)(?:(?!\r?\nEOF(?:\r?\n|\z))[\s\S])*\r?\nEOF\r?\n[ \t]*\)""", RegexOptions.None, 200)]
    private static partial Regex HeredocMessage();

    /// <summary>A PowerShell literal here-string, from here: it ends at the first line that starts with '@.</summary>
    [GeneratedRegex(@"\G@'[ \t]*(?=\r?\n)(?:(?!\r?\n[ \t]*['\u2018-\u201B]@)[^""])*(?<!\\)\r?\n'@", RegexOptions.None, 200)]
    private static partial Regex HereString();

    /// <summary>What comes before a literal message: a commit's, a stash's or a pull request's message option.</summary>
    [GeneratedRegex(@"\A\s*(?:git\s+(?:commit|stash\s+push)\b[^\n]*\s(?:-m|-am|--message)|gh\s+pr\s+create\b[^\n]*\s(?:(?-i:-t|-b)|--title|--body))\s+\z", RegexOptions.IgnoreCase)]
    private static partial Regex MessageFlag();

    /// <summary>@name at the start of a word, which PowerShell spreads; not a scoped package such as @types/node.</summary>
    [GeneratedRegex(@"(?<![^\s;|&,(])@(?=[\w?:])(?![\w.-]+/)")]
    private static partial Regex Splat();

    /// <summary>A git command that names a remote, and what follows it in its command.</summary>
    [GeneratedRegex(@"\bgit\s+(?:push|pull|fetch)\b(?<rest>[^|;&\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteCommand();

    /// <summary>A carriage return that no line feed follows.</summary>
    [GeneratedRegex(@"\r(?!\n)")]
    private static partial Regex LoneCarriageReturn();

    /// <summary>A short name with an extension, such as DIRECT~1.PRO for Directory.Build.props.</summary>
    [GeneratedRegex(@"~\d+\.[^.]+$")]
    private static partial Regex ShortNameWithExtension();

    /// <summary>A redirection that ends a command: 2&gt;&amp;1, to /dev/null, or to a file whose path the rules judge.</summary>
    [GeneratedRegex(@"\s*(?:\d?>>?\s*(?:&\d|/dev/null|[\w.@\\/-]+)|&>\s*/dev/null)\z")]
    private static partial Regex Redirection();

    /// <summary>A change of folder at the start of a command, and its target if any.</summary>
    [GeneratedRegex(@"(?:^|[;&|(\n\r{])\s*(?:cd|chdir|pushd|sl|set-location|push-location)(?=\s|$|[;&|)])(?:[ \t]+(?<target>[^\s;&|)]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeFolder();

    [GeneratedRegex(@"\b(?:GetFolderPath|GetTempPath|ExpandEnvironmentVariables)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FolderFunction();

    [GeneratedRegex(@"(?:%(?<name>[A-Za-z_][\w()]*)%|\$\{env:(?<name>[A-Za-z_][\w()]*)\}|\$env:(?<name>[A-Za-z_][\w()]*)|\$\{?(?<name>[A-Za-z_]\w*)\}?)(?<separator>[\\/])?")]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]")]
    private static partial Regex InnerDrive();

    /// <summary>A drive in Git Bash: /c/Users/…, or /c alone, its root.</summary>
    [GeneratedRegex(@"^/(?<drive>[A-Za-z])(?:/(?<rest>.*))?$")]
    private static partial Regex GitBashDrive();

    /// <summary>A folder at the root of the drive, such as /Users or /tmp: two letters at least, so that /s stays a switch.</summary>
    [GeneratedRegex(@"^/[^/\s]{2,}$")]
    private static partial Regex RootFolder();

    [GeneratedRegex(@"^[A-Za-z]:")]
    private static partial Regex DriveWord();

    [GeneratedRegex(@"^/[^/]+/")]
    private static partial Regex SlashRooted();

    [GeneratedRegex(@"(?:^|[\\/])\.\.(?:[\\/]|$)")]
    private static partial Regex UpFolder();
}
