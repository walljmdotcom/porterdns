#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using TechnitiumLibrary.IO;

namespace DnsServerCore.Blocking;

internal sealed record ImportedRule(BlockingAction Action, BlockingRuleKind Kind, string Value);

/// <summary>A group to make, with the lists it uses and its rules. Null <paramref name="Name"/> is Everyone.</summary>
internal sealed record ImportedGroup(string? Name, List<ListSource> Lists, List<ImportedRule> Rules);

/// <summary>
/// What upstream's blocking held, read for one import into porter.db: the lists by source, the groups with their
/// lists and rules, how often lists download, and what the import couldn't carry over.
/// </summary>
/// <param name="Lists">Each list's source and whether it blocks or allows. A source is listed once.</param>
/// <param name="UpdateIntervalHours">Null when no file said.</param>
/// <param name="Files">The files read, for the log.</param>
/// <param name="Notes">Lines for the log about what was left behind.</param>
internal sealed record ImportedBlocking(
    Dictionary<ListSource, BlockingAction> Lists,
    List<ImportedGroup> Groups,
    int? UpdateIntervalHours,
    List<string> Files,
    List<string> Notes
);

/// <summary>
/// Reads upstream's blocking out of a config folder: the built-in allowed.config, blocked.config, and
/// blocklist.config, and the Advanced Blocking app's dnsApp.config.
/// </summary>
/// <remarks>
/// The built-in files and the app group that a catch-all network (0.0.0.0/0 or ::/0) maps to become Everyone, since
/// that is the group every client was in. The app's other groups keep their names, lists, and rules, with no devices
/// in them: the app put a client in a group by its network, and Porter puts a device in a group, so the import logs
/// each network the app had mapped for someone to assign its devices. A group's own answer style isn't carried over,
/// because Porter answers every blocked name one way.
/// </remarks>
internal static class BlockingImport
{
    private static readonly string[] CatchAllNetworks = ["0.0.0.0/0", "::/0", "[::]/0"];

    /// <exception cref="InvalidDataException">A file is there but can't be read. Nothing was imported.</exception>
    public static ImportedBlocking Read(string configFolder)
    {
        ImportedBlocking imported = new([], [], null, [], []);
        ImportedGroup everyone = new(null, [], []);
        imported.Groups.Add(everyone);

        int? interval = null;

        ReadFile(
            Path.Combine(configFolder, "allowed.config"),
            imported,
            stream => AddNames(everyone, ReadNames(stream, "AZ"), BlockingAction.Allow, imported.Notes)
        );
        ReadFile(
            Path.Combine(configFolder, "blocked.config"),
            imported,
            stream => AddNames(everyone, ReadNames(stream, "BZ"), BlockingAction.Block, imported.Notes)
        );
        ReadFile(
            Path.Combine(configFolder, "blocklist.config"),
            imported,
            stream => interval = ReadBlockListConfig(stream, imported, everyone)
        );

        string apps = Path.Combine(configFolder, "apps");
        if (Directory.Exists(apps))
        {
            foreach (string folder in Directory.GetDirectories(apps).Order(StringComparer.Ordinal))
            {
                string config = Path.Combine(folder, "dnsApp.config");
                ReadFile(
                    config,
                    imported,
                    stream => interval = ReadAppConfig(stream, config, imported, everyone) ?? interval
                );
            }
        }

        return imported with { UpdateIntervalHours = interval };
    }

    private static void ReadFile(string file, ImportedBlocking imported, Action<Stream> read)
    {
        if (!File.Exists(file))
            return;

        int files = imported.Files.Count;
        try
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read);
            read(stream);
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException(
                "Blocking could not import '" + file + "' into porter.db, so nothing was imported: " + ex.Message
                + " Fix or remove the file and start again.",
                ex
            );
        }

        // An app's config that isn't the Advanced Blocking app's adds nothing, and isn't an imported file.
        if ((imported.Files.Count == files) && !file.EndsWith("dnsApp.config", StringComparison.Ordinal))
            imported.Files.Add(file);
    }

    /// <summary>Adds a rule for each name upstream listed, and a note for each name this engine can't read.</summary>
    private static void AddNames(ImportedGroup group, List<string> names, BlockingAction action, List<string> notes)
    {
        foreach (string name in names)
        {
            ListLine line = BlockingNames.ParseLine(name);
            if (line.Kind == ListLineKind.Name)
            {
                group.Rules.Add(new ImportedRule(action, BlockingRuleKind.Domain, line.Text));
                continue;
            }

            notes.Add(
                "The " + (action == BlockingAction.Allow ? "allowed" : "blocked") + " name '" + name
                + "' isn't a domain name, so it was left behind."
            );
        }
    }

    /// <summary>The names in allowed.config or blocked.config: a two-letter mark, a version, a count, and the names.
    /// </summary>
    private static List<string> ReadNames(Stream stream, string mark)
    {
        BinaryReader reader = new(stream);
        if (Encoding.ASCII.GetString(reader.ReadBytes(2)) != mark)
            throw new InvalidDataException("The file doesn't start with " + mark + ".");

        byte version = reader.ReadByte();
        if (version != 1)
            throw new InvalidDataException("Version " + version + " isn't supported.");

        int count = reader.ReadInt32();
        List<string> names = new(Math.Clamp(count, 0, 1024));
        for (int i = 0; i < count; i++)
            names.Add(stream.ReadShortString());

        return names;
    }

    /// <summary>blocklist.config: the list URLs, with ! in front of an allow list, and the update interval.</summary>
    /// <returns>The hours between downloads.</returns>
    private static int ReadBlockListConfig(Stream stream, ImportedBlocking imported, ImportedGroup everyone)
    {
        BinaryReader reader = new(stream);
        if (Encoding.ASCII.GetString(reader.ReadBytes(2)) != "BL")
            throw new InvalidDataException("The file doesn't start with BL.");

        byte version = reader.ReadByte();
        if (version != 1)
            throw new InvalidDataException("Version " + version + " isn't supported.");

        int count = reader.ReadByte();
        for (int i = 0; i < count; i++)
            AddBuiltInListUrl(imported, everyone, stream.ReadShortString());

        return reader.ReadInt32();
    }

    /// <summary>Adds the lists DNS_SERVER_BLOCK_LIST_URLS named on a first start to Everyone.</summary>
    public static void AddFirstStartLists(ImportedBlocking imported, IReadOnlyList<string> urls)
    {
        ImportedGroup everyone = imported.Groups.Single(static group => group.Name is null);
        foreach (string url in urls)
            AddBuiltInListUrl(imported, everyone, url);
    }

    /// <summary>
    /// Adds one of upstream's built-in block list URLs: one starting with ! is a list of names to allow, and one
    /// starting with # is a comment.
    /// </summary>
    private static void AddBuiltInListUrl(ImportedBlocking imported, ImportedGroup everyone, string entry)
    {
        string url = entry.Trim();
        if ((url.Length == 0) || (url[0] == '#'))
            return;

        bool allow = url[0] == '!';
        AddList(imported, everyone, allow ? url[1..] : url, allow ? BlockingAction.Allow : BlockingAction.Block);
    }

    /// <summary>The Advanced Blocking app's config, or nothing when the file is some other app's.</summary>
    /// <returns>The hours between downloads, or null when this isn't the app's config.</returns>
    private static int? ReadAppConfig(Stream stream, string file, ImportedBlocking imported, ImportedGroup everyone)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(stream);
        }
        catch (JsonException)
        {
            // An app keeps its config in whatever form it likes, so text that isn't JSON is another app's.
            return null;
        }

        using JsonDocument parsed = document;
        JsonElement root = parsed.RootElement;
        if (
            (root.ValueKind != JsonValueKind.Object)
            || !root.TryGetProperty("networkGroupMap", out JsonElement networks)
            || !root.TryGetProperty("groups", out JsonElement groups)
            || (groups.ValueKind != JsonValueKind.Array)
        )
        {
            return null;
        }

        imported.Files.Add(file);

        // The group every client fell into is Everyone here. Each other mapping is for a person to redo by device.
        string? catchAll = null;
        if (networks.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty network in networks.EnumerateObject())
            {
                string? group = network.Value.GetString();
                if (CatchAllNetworks.Contains(network.Name, StringComparer.OrdinalIgnoreCase))
                    catchAll ??= group;
                else
                {
                    imported.Notes.Add(
                        "The Advanced Blocking app put the network " + network.Name + " in the group '" + group
                        + "'. Move its devices there on their pages under Clients."
                    );
                }
            }
        }

        if (
            root.TryGetProperty("localEndPointGroupMap", out JsonElement endPoints)
            && (endPoints.ValueKind == JsonValueKind.Object)
        )
        {
            foreach (JsonProperty endPoint in endPoints.EnumerateObject())
            {
                imported.Notes.Add(
                    "The Advanced Blocking app chose the group '" + endPoint.Value.GetString()
                    + "' for queries arriving at " + endPoint.Name
                    + ". Porter chooses a group by device only, so this was left behind."
                );
            }
        }

        foreach (JsonElement source in groups.EnumerateArray())
        {
            string name = source.TryGetProperty("name", out JsonElement value) ? value.GetString() ?? "" : "";
            bool isEveryone = string.Equals(name, catchAll, StringComparison.Ordinal)
                || string.Equals(name, "Everyone", StringComparison.OrdinalIgnoreCase);

            ImportedGroup group = everyone;
            if (!isEveryone)
            {
                group = new ImportedGroup(name, [], []);
                imported.Groups.Add(group);
            }

            if (
                source.TryGetProperty("enableBlocking", out JsonElement enabled)
                && (enabled.ValueKind == JsonValueKind.False)
            )
            {
                imported.Notes.Add(
                    "The Advanced Blocking app's group '" + name
                    + "' had blocking turned off, so it was imported with no lists and no rules."
                );
                continue;
            }

            foreach (string property in (string[])["blockListUrls", "regexBlockListUrls", "adblockListUrls"])
                AddLists(imported, group, source, property, BlockingAction.Block);

            foreach (string property in (string[])["allowListUrls", "regexAllowListUrls"])
                AddLists(imported, group, source, property, BlockingAction.Allow);

            AddRules(imported, group, source, "allowed", BlockingAction.Allow, BlockingRuleKind.Domain);
            AddRules(imported, group, source, "blocked", BlockingAction.Block, BlockingRuleKind.Domain);
            AddRules(imported, group, source, "allowedRegex", BlockingAction.Allow, BlockingRuleKind.Pattern);
            AddRules(imported, group, source, "blockedRegex", BlockingAction.Block, BlockingRuleKind.Pattern);
        }

        int hours = 24;
        if (
            root.TryGetProperty("blockListUrlUpdateIntervalHours", out JsonElement interval)
            && interval.TryGetInt32(out int configured)
        )
        {
            hours = configured;
        }

        return Math.Clamp(hours, 0, BlockingManager.MaxUpdateIntervalHours);
    }

    /// <summary>A group's list URLs under one property, each a string or an object with a url.</summary>
    private static void AddLists(
        ImportedBlocking imported,
        ImportedGroup group,
        JsonElement source,
        string property,
        BlockingAction action
    )
    {
        if (!source.TryGetProperty(property, out JsonElement urls) || (urls.ValueKind != JsonValueKind.Array))
            return;

        foreach (JsonElement entry in urls.EnumerateArray())
        {
            string? url = entry.ValueKind == JsonValueKind.Object
                ? (entry.TryGetProperty("url", out JsonElement value) ? value.GetString() : null)
                : entry.GetString();

            if (!string.IsNullOrWhiteSpace(url))
                AddList(imported, group, url.Trim(), action);
        }
    }

    private static void AddList(ImportedBlocking imported, ImportedGroup group, string url, BlockingAction action)
    {
        ListSource? source = ListSource.FromUrl(url) ?? LocalFileOf(url);
        if (source is null)
        {
            imported.Notes.Add(
                "The list at '" + url + "' isn't at an http or https address or in a " + ListSource.LocalFolder
                + " folder, so it was left behind."
            );
            return;
        }

        if (imported.Lists.TryGetValue(source, out BlockingAction existing) && (existing != action))
        {
            imported.Notes.Add(
                "The list at " + source.Value + " was used both to block and to allow. It was imported to "
                + (existing == BlockingAction.Allow ? "allow" : "block") + " only."
            );
            return;
        }

        if (imported.Lists.TryAdd(source, action) && source.Local)
        {
            imported.Notes.Add(
                "The list file " + url + " is read from '" + source.Value + "' in the config folder's "
                + ListSource.LocalFolder + " folder at each update."
            );
        }

        if (!group.Lists.Contains(source))
            group.Lists.Add(source);
    }

    /// <summary>
    /// The local list for a file URL whose folder is named blocklists: the same file name in this config folder's
    /// blocklists folder, where upstream's config folder kept it. Null for any other file URL.
    /// </summary>
    private static ListSource? LocalFileOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || !address.IsFile)
            return null;

        // Segments stay escaped and split on '/' only, so they read the same whatever system wrote the URL.
        string[] segments = address.Segments;
        if (
            (segments.Length < 3)
            || !string.Equals(segments[^2], ListSource.LocalFolder + "/", StringComparison.Ordinal)
        )
        {
            return null;
        }

        return ListSource.FromFileName(Uri.UnescapeDataString(segments[^1]));
    }

    private static void AddRules(
        ImportedBlocking imported,
        ImportedGroup group,
        JsonElement source,
        string property,
        BlockingAction action,
        BlockingRuleKind kind
    )
    {
        if (!source.TryGetProperty(property, out JsonElement values) || (values.ValueKind != JsonValueKind.Array))
            return;

        foreach (JsonElement entry in values.EnumerateArray())
        {
            string text = (entry.GetString() ?? "").Trim();
            if (text.Length == 0)
                continue;

            if (kind == BlockingRuleKind.Pattern)
            {
                // The app matched without regard to case. This engine matches the lower-case name, so the pattern
                // is told to ignore case and behaves the same.
                string pattern = "(?i)" + text;
                if (BlockingNames.TryCompile(pattern) is null)
                {
                    imported.Notes.Add(
                        "The pattern '" + text + "' uses something Porter's patterns can't run, such as a "
                        + "lookaround, so it was left behind."
                    );
                }
                else
                {
                    group.Rules.Add(new ImportedRule(action, kind, pattern));
                }
            }
            else
            {
                AddNames(group, [text], action, imported.Notes);
            }
        }
    }
}
