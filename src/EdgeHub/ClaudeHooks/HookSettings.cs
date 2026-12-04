using System.Net;
using EdgeHub.ClaudeSessions;

namespace EdgeHub.ClaudeHooks;

/// <summary>
/// The hooks' settings, read once when the service starts. A settings file changed while the service runs (by an agent
/// working in this very folder, say) changes neither the token, nor the rules, nor the tablets until the next start.
/// </summary>
public sealed class HookSettings
{
    /// <param name="options">The <c>ClaudeCode</c> section, as validated at startup.</param>
    /// <param name="serviceFolder">The service's own folder (its content root): no request may change it from the tablet.</param>
    public HookSettings(ClaudeCodeOptions options, string? serviceFolder)
    {
        ArgumentNullException.ThrowIfNull(options);
        TokenHash = options.HookTokenHash;
        Wait = TimeSpan.FromSeconds(options.PermissionTimeoutSeconds);
        Rules = new SensitiveRules(options.SensitiveCommands ?? SensitiveRules.Defaults, serviceFolder, tabletCommands: options.TabletCommands);
        Tablets = options.Tablets();
    }

    /// <summary>The hash of the hooks' token; empty when the hooks are off.</summary>
    public string TokenHash { get; }

    public TimeSpan Wait { get; }

    public SensitiveRules Rules { get; }

    /// <summary>The only devices that may decide, when the list is set.</summary>
    public IReadOnlyList<IPAddress> Tablets { get; }
}
