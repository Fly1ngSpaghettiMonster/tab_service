using System.Reflection;

namespace TabService;

/// <summary>The version baked in at build time, e.g. "2026.12.01-35122+abc1234". Local builds are "dev".</summary>
public static class AppVersion
{
    private static readonly Assembly Assembly = typeof(AppVersion).Assembly;

    private static readonly string[] Informational =
        (Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev").Split('+', 2);

    /// <summary>Public version, e.g. "2026.12.01-35122".</summary>
    public static string Display { get; } = Informational[0];

    /// <summary>Short commit hash. Only for logs: never expose it over HTTP.</summary>
    public static string Commit { get; } = Informational.Length > 1 && Informational[1].Length > 0 ? Informational[1] : "unknown";

    /// <summary>Assembly version, e.g. "2026.1201.35122.0".</summary>
    public static string AssemblyVersion { get; } = Assembly.GetName().Version?.ToString() ?? "unknown";
}
