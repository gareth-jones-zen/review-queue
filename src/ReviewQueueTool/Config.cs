using PyCompat;
using Tomlyn;
using Tomlyn.Model;

namespace ReviewQueueTool;

/// <summary>Settings that can't be used, or a request that can't be met: the command line reports the message and
/// exits 2.</summary>
public class UsageException(string message) : Exception(message);

/// <summary>The settings file: which queue, and what to do with each kind of item.
/// <code>
/// base = "base-config.toml"      # optional: settings shared with other tools ([review]'s file and lock can come from it)
///
/// [review]
/// file = "%LOCALAPPDATA%/my-tools/review.json"   # the queue
/// lock = "my-tools-review"                        # optional: the writers' lock (default: from the folder's name)
///
/// stale_days = 14                # list: a source's items older than this are counted as probably stale
///
/// [show]                         # optional: notes list adds after an item's title, for fields it has
/// dictation = "{count} dictation candidate(s)"   # {count}: a list's size; {value}: the field as text
///
/// [guide]                        # optional: what to do with an item, by "source/type", or "source" for any type
/// "preps/prep" = "Say which preps are ready."
/// ev = "Raise each question."
/// </code>
/// The file is read strictly: an unknown key or a value of the wrong type is an error that names it.</summary>
public sealed class Config
{
    public const string EnvConfig = "REVIEW_QUEUE_CONFIG";

    // Explicit "\n" (a raw literal would take the .cs file's line endings), written with CRLF.
    public const string Template =
        "# review-queue settings. See the README.\n" +
        "# base = \"base-config.toml\"   # settings shared with other tools\n" +
        "\n" +
        "[review]\n" +
        "file = \"%LOCALAPPDATA%/review-queue/review.json\"   # the queue\n" +
        "# lock = \"my-tools-review\"     # the writers' lock, if other programs write with another name\n" +
        "\n" +
        "# [guide]                      # what to do with an item: \"source/type\", or \"source\" for any type\n" +
        "# \"my-tool/question\" = \"Ask, then mark it done.\"\n";

    public static readonly string[] KnownKeys = ["review", "guide", "show", "stale_days"];

    public required string Path { get; init; }
    public required string File { get; init; }
    public string? Lock { get; init; }
    public IReadOnlyDictionary<string, string> Guide { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<KeyValuePair<string, string>> Show { get; init; } = [];
    public int StaleDays { get; init; } = 14;

    /// <summary>What to do with an item: its "source/type" guide, else its source's, else "".</summary>
    public string GuideFor(string source, string type) =>
        Guide.TryGetValue($"{source}/{type}", out var exact) ? exact : Guide.TryGetValue(source, out var any) ? any : "";

    public static string? Environment(string name) =>
        string.IsNullOrEmpty(name) || name.Contains('\0') ? null : System.Environment.GetEnvironmentVariable(name);

    public static string DefaultPath(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var appData = env("APPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(appData) ? PyPath.Home(env) : appData, "review-queue", "config.toml"));
    }

    public static Config Load(string? path = null, Func<string, string?>? env = null)
    {
        env ??= Environment;
        var given = !string.IsNullOrEmpty(path) ? path : env(EnvConfig) is { Length: > 0 } fromEnv ? fromEnv : DefaultPath(env);
        var full = PyPath.Resolve(given);
        if (!System.IO.File.Exists(full))
            throw new UsageException($"No settings file at {full}. Run `review-queue config` to create one.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                text = text[1..];
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            raw = read.Raw;
            env = read.Env;
        }
        catch (TomlException error)
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
        catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or UsageException))
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        foreach (var key in raw.Keys)
            if (!KnownKeys.Contains(key))
                throw new UsageException($"{full}: unknown setting '{key}' (known: {string.Join(", ", KnownKeys)}).");

        if (!raw.TryGetValue("review", out var r) || r is not TomlTable review)
            throw new UsageException($"{full}: needs a [review] table, with file = the queue's path.");
        foreach (var key in review.Keys)
            if (key is not ("file" or "lock" or "source"))   // source: a base's [review] may carry one; it isn't used here
                throw new UsageException($"{full}: [review] has an unknown setting '{key}' (known: file, lock).");
        string? Text(string key) => review.TryGetValue(key, out var value)
            ? value is string { Length: > 0 } s ? s : throw new UsageException($"{full}: [review] {key} should be text, and not empty.")
            : null;
        var file = Text("file") ?? throw new UsageException($"{full}: [review] needs file, the queue's path.");
        var dir = System.IO.Path.GetDirectoryName(full)!;
        var expanded = PyPath.ExpandVars(PyPath.ExpandUser(file, env), env);
        var lockName = Text("lock");
        if (lockName is not null && lockName.Contains('\\'))
            throw new UsageException($"{full}: [review] lock can't contain a backslash.");

        var guide = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.TryGetValue("guide", out var g))
        {
            if (g is not TomlTable table)
                throw new UsageException($"{full}: [guide] should be a table of \"source/type\" = \"what to do\".");
            foreach (var (key, value) in table)
                guide[key] = value is string text ? text : throw new UsageException($"{full}: [guide] {key} should be text.");
        }
        var show = new List<KeyValuePair<string, string>>();
        if (raw.TryGetValue("show", out var sh))
        {
            if (sh is not TomlTable table)
                throw new UsageException($"{full}: [show] should be a table of field = \"note, with {{count}} or {{value}}\".");
            foreach (var (key, value) in table)
                show.Add(new(key, value is string text ? text : throw new UsageException($"{full}: [show] {key} should be text.")));
        }
        var staleDays = 14;
        if (raw.TryGetValue("stale_days", out var sd))
            staleDays = sd is long n && n is >= 1 and <= 3650 ? (int)n : throw new UsageException($"{full}: stale_days should be a whole number, 1 or more.");
        return new Config
        {
            Show = show,
            StaleDays = staleDays,
            Path = full,
            File = PyPath.IsAbsolute(expanded) ? PyPath.Pure(expanded) : PyPath.ResolveAgainst(dir, expanded),
            Lock = lockName,
            Guide = guide,
        };
    }

    public static string CreateDefault(string? path, Func<string, string?>? env = null)
    {
        var full = PyPath.Resolve(!string.IsNullOrEmpty(path) ? path : DefaultPath(env));
        if (!System.IO.File.Exists(full))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllText(full, Template.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(false));
        }
        return full;
    }
}
