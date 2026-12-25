namespace RevitMCP;

// A client can narrow the tools for its own bridge. Only Revit can grant script trust.
internal enum AccessMode { ReadOnly, Model, Code }

internal enum ToolMode { Direct, Compact, Discover }

internal static class Target
{
#if REVIT2025
    public const int Year = 2025;
    public const string ServerName = "revitmcp-native-2025";
#else
    public const int Year = 2027;
    public const string ServerName = "revitmcp-native";
#endif
    public const int ApiMajor = Year - 2000;
    internal static string Version { get; } = typeof(Target).Assembly.GetName().Version!.ToString(3);

    public static string[] LaunchArgs(AccessMode access, ToolMode mode, int? pid = null, int deferAfter = 0)
    {
        List<string> flags = ["--stdio"];
        if (pid != null) flags.AddRange(["--pid", pid.Value.ToString()]);
        flags.Add(access switch
        {
            AccessMode.ReadOnly => "--read-only",
            AccessMode.Model => "--no-code",
            AccessMode.Code => "--allow-code",
            _ => throw new ArgumentOutOfRangeException(nameof(access))
        });
        if (mode != ToolMode.Direct) flags.Add(mode switch
        {
            ToolMode.Compact => "--compact",
            ToolMode.Discover => "--discover",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        });
        if (deferAfter != 0)
        {
            if (deferAfter is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(deferAfter));
            flags.AddRange(["--defer-after", deferAfter.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }
        return flags.ToArray();
    }
}
