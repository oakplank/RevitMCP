namespace RevitMCP;

// A plumbing category alone says nothing about the fixture's function.
// Only use unambiguous tokens. A custom, multilingual or combined family
// without one clear role stays available for explicit visual verification.
internal static class FixtureKind
{
    internal static string? Recognize(string text)
    {
        var words = text.ToLowerInvariant().Split([' ', '-', '_', '.', '/', '(', ')', ','], StringSplitOptions.RemoveEmptyEntries);
        bool Has(string word) => words.Contains(word);
        var kinds = new HashSet<string>();
        if (Has("toilet") || Has("wc") || (Has("water") && Has("closet"))) kinds.Add("toilet");
        if (Has("urinal")) kinds.Add("urinal");
        if (Has("drain")) kinds.Add("drain");
        if (Has("shower")) kinds.Add("shower");
        if (Has("tub") || Has("bathtub")) kinds.Add("tub");
        if (Has("sink") || Has("lavatory") || Has("washbasin") || Has("basin"))
            kinds.Add(Has("kitchen") ? "kitchen sink" : Has("lavatory") || Has("vanity") ? "lavatory" : "sink");
        return kinds.Count == 1 ? kinds.Single() : null;
    }

    internal static bool? Matches(string requested, string family)
    {
        var want = Recognize(requested);
        var found = Recognize(family);
        if (want == null || found == null) return null;
        if (want == found || want == "sink" && found is "kitchen sink" or "lavatory") return true;
        if (found == "sink" && want is "kitchen sink" or "lavatory") return null;
        return false;
    }
}
