namespace CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

/// <summary>One access control entry as printed by icacls ("BUILTIN\Users:(OI)(CI)(RX)").</summary>
public sealed record IcaclsEntry(string Principal, bool Deny, bool Inherited, IReadOnlyList<string> Flags, IReadOnlyList<string> Rights)
{
    /// <summary>"full", "modify", "readExecute", "read", "write", "none" or "special".</summary>
    public string Level => IcaclsParser.LevelOf(Rights);
}

/// <summary>
/// Parses icacls output. Used instead of Get-Acl, which returns no rules when run as SYSTEM under PowerShell 7 on
/// our servers. Account names may be localized; the rights letters and the "name:(...)" layout are not. The summary
/// line ("Successfully processed 1 files...") and blank lines have no ":(" and are skipped.
/// </summary>
public static class IcaclsParser
{
    private static readonly HashSet<string> InheritanceFlags = new(StringComparer.OrdinalIgnoreCase) { "OI", "CI", "IO", "NP", "I" };

    public static List<IcaclsEntry> Parse(string output, string path)
    {
        var entries = new List<IcaclsEntry>();
        var first = true;
        foreach (var raw in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = raw.TrimEnd();
            if (first && line.Length > 0)
            {
                first = false;
                // The first line starts with the path exactly as it was passed.
                if (line.StartsWith(path, StringComparison.OrdinalIgnoreCase))
                {
                    line = line[path.Length..];
                }
            }

            line = line.Trim();
            var cut = line.LastIndexOf(":(", StringComparison.Ordinal);
            if (cut <= 0 || !line.EndsWith(')'))
            {
                continue;
            }

            var principal = line[..cut].Trim();
            var groups = SplitGroups(line[(cut + 1)..]);
            if (principal.Length == 0 || groups.Count == 0)
            {
                continue;
            }

            var deny = false;
            var flags = new List<string>();
            var rights = new List<string>();
            foreach (var group in groups)
            {
                if (group.Equals("DENY", StringComparison.OrdinalIgnoreCase))
                {
                    deny = true;
                }
                else if (InheritanceFlags.Contains(group))
                {
                    flags.Add(group.ToUpperInvariant());
                }
                else
                {
                    rights.AddRange(group.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }

            entries.Add(new IcaclsEntry(principal, deny, flags.Contains("I"), flags, rights));
        }

        return entries;
    }

    /// <summary>"(OI)(CI)(RX,W)" → ["OI", "CI", "RX,W"].</summary>
    private static List<string> SplitGroups(string text)
    {
        var groups = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '(')
            {
                return [];
            }

            var end = text.IndexOf(')', i);
            if (end < 0)
            {
                return [];
            }

            groups.Add(text[(i + 1)..end]);
            i = end + 1;
        }

        return groups;
    }

    public static string LevelOf(IReadOnlyList<string> rights)
    {
        var set = rights.Select(r => r.ToUpperInvariant()).ToHashSet();
        if (set.Contains("F") || set.Contains("GA"))
        {
            return "full";
        }

        if (set.Contains("M"))
        {
            return "modify";
        }

        if (set.Contains("RX") || (set.Contains("GE") && set.Contains("GR")) || (set.Contains("RD") && set.Contains("X") && set.Contains("REA")))
        {
            return "readExecute";
        }

        if (set.Contains("R") || set.Contains("GR"))
        {
            return "read";
        }

        if (set.Contains("W") || set.Contains("GW"))
        {
            return "write";
        }

        if (set.Contains("N"))
        {
            return "none";
        }

        return "special";
    }

    /// <summary>At least Read &amp; Execute (RX, Modify or Full).</summary>
    public static bool GrantsReadExecute(string level) => level is "full" or "modify" or "readExecute";

    /// <summary>
    /// "CC_acme" matches "SERVER\CC_acme" and "CC_acme"; "SERVER\CC_acme" matches only itself. Case-insensitive.
    /// </summary>
    public static bool Matches(string entryPrincipal, string wanted)
    {
        if (string.Equals(entryPrincipal, wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (wanted.Contains('\\'))
        {
            return false;
        }

        var slash = entryPrincipal.LastIndexOf('\\');
        return slash >= 0 && string.Equals(entryPrincipal[(slash + 1)..], wanted, StringComparison.OrdinalIgnoreCase);
    }
}
