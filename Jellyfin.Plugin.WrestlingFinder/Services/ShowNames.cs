using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Turns what was typed for a weekly show ("raw", "smackdown", "dynamite") into its full name ("WWE Raw").
/// </summary>
public static class ShowNames
{
    /// <summary>
    /// Known weekly shows: full name, then the words people type for it.
    /// </summary>
    private static readonly (string Name, string[] Aliases)[] Shows =
    {
        ("WWE Raw", new[] { "raw", "monday night raw", "wwe raw", "wwf raw", "raw is war", "wwe monday night raw" }),
        ("WWE SmackDown", new[] { "smackdown", "smack down", "wwe smackdown", "friday night smackdown", "wwf smackdown", "sd", "smackdown live" }),
        ("WWE NXT", new[] { "nxt", "wwe nxt" }),
        ("WWE Main Event", new[] { "main event", "wwe main event" }),
        ("WWE Speed", new[] { "speed", "wwe speed" }),
        ("WWE Saturday Night's Main Event", new[] { "snme", "saturday nights main event", "saturday night's main event" }),
        ("WWE NXT Level Up", new[] { "level up", "nxt level up" }),
        ("WWE Superstars", new[] { "superstars", "wwe superstars" }),
        ("WWE Heat", new[] { "heat", "sunday night heat", "wwf heat", "wwe heat" }),
        ("WWE Velocity", new[] { "velocity", "wwe velocity" }),
        ("ECW on Sci Fi", new[] { "ecw on sci fi", "ecw on scifi", "wwe ecw" }),
        ("AEW Dynamite", new[] { "dynamite", "aew dynamite" }),
        ("AEW Collision", new[] { "collision", "aew collision" }),
        ("AEW Rampage", new[] { "rampage", "aew rampage" }),
        ("AEW Dark", new[] { "aew dark", "dark" }),
        ("AEW Dark: Elevation", new[] { "elevation", "aew elevation", "dark elevation" }),
        ("TNA iMPACT!", new[] { "impact", "tna impact", "impact wrestling", "tna", "tna impact!" }),
        ("ROH Honor Club TV", new[] { "roh", "roh tv", "ring of honor", "honor club" }),
        ("WCW Monday Nitro", new[] { "nitro", "monday nitro", "wcw nitro" }),
        ("WCW Thunder", new[] { "thunder", "wcw thunder" }),
        ("WCW Saturday Night", new[] { "wcw saturday night" }),
        ("ECW Hardcore TV", new[] { "hardcore tv", "ecw hardcore tv", "ecw tv", "ecw" }),
        ("ECW on TNN", new[] { "ecw on tnn", "ecw tnn", "tnn" }),
        ("WCW Worldwide", new[] { "worldwide", "wcw worldwide" }),
        ("WCW Pro", new[] { "wcw pro", "pro" }),
        ("WCW Power Hour", new[] { "power hour", "wcw power hour" }),
        ("WCW Main Event", new[] { "wcw main event" }),
        ("WCW Prime", new[] { "wcw prime", "prime" }),
        ("WCW Clash of the Champions", new[] { "clash", "clash of the champions", "wcw clash" }),
        ("TNA Weekly PPV", new[] { "tna weekly ppv", "weekly ppv", "nwa tna weekly ppv" }),
        ("NJPW World Pro-Wrestling", new[] { "njpw", "new japan" }),
        ("MLW Fusion", new[] { "fusion", "mlw fusion" }),
        ("NWA Powerrr", new[] { "powerrr", "nwa powerrr" })
    };

    /// <summary>
    /// Gets every known show name, for suggestions.
    /// </summary>
    public static IEnumerable<string> All => Shows.Select(s => s.Name);

    /// <summary>
    /// Returns the full show name for what was typed, or the typed text tidied up if it isn't known.
    /// </summary>
    /// <param name="typed">What the user typed.</param>
    /// <returns>Show name.</returns>
    public static string Resolve(string typed)
    {
        var key = Normalise(typed);
        foreach (var (name, aliases) in Shows)
        {
            if (Normalise(name) == key || aliases.Any(a => Normalise(a) == key))
            {
                return name;
            }
        }

        return TitleCase(Regex.Replace(typed.Trim(), @"\s+", " "));
    }

    private static string Normalise(string s) => Regex.Replace(s.ToLowerInvariant().Replace("'", string.Empty, StringComparison.Ordinal), @"[^a-z0-9]+", " ").Trim();

    private static string TitleCase(string s) =>
        string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => IsAcronym(w) ? w.ToUpperInvariant()
                : w.Any(char.IsUpper) ? w
                : char.ToUpperInvariant(w[0]) + w[1..]));

    private static bool IsAcronym(string w) =>
        new[] { "wwe", "wwf", "aew", "tna", "roh", "nxt", "wcw", "ecw", "nwa", "mlw", "njpw", "gcw", "pwg" }.Contains(w.ToLowerInvariant());
}
